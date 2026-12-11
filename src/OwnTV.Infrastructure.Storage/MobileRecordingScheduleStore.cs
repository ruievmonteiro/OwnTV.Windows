using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IRecordingScheduleStore" /> on the Room model (Wave 5): reminder-only
/// schedules are <c>programme_reminders</c> rows; capture schedules are one-off Room
/// <c>recordings</c> rows (status Scheduled, ruleId null) — the same row the capture later updates
/// through <see cref="MobileRecordingStore" />. Because the two Room tables have independent id
/// spaces, capture schedules expose the negated recording id (documented store encoding; reminder
/// ids stay positive). Schedule logos for reminders live in
/// <c>windows_reminder_extensions</c>; capture lead minutes in
/// <c>windows_recording_extensions</c>. Deleting a schedule never deletes local capture files.
/// </summary>
public sealed class MobileRecordingScheduleStore(MobileDatabase database) : IRecordingScheduleStore
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<RecordingSchedule> AddAsync(RecordingSchedule schedule, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var profileId = await MobileRecordingResolve.ProfileIdAsync(conn, token).ConfigureAwait(false);
            var channel = await MobileRecordingResolve.ChannelAsync(conn, schedule.ChannelKey, token).ConfigureAwait(false);
            var createdAt = schedule.CreatedAtUtcMs == 0
                ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                : schedule.CreatedAtUtcMs;

            if (!schedule.Capture)
            {
                var reminderId = await ReminderDao.UpsertAsync(conn, new ReminderEntity
                {
                    ProfileId = profileId,
                    ChannelId = channel.ChannelId,
                    ChannelName = schedule.ChannelName,
                    EpgChannelId = channel.EpgChannelId,
                    Title = schedule.Title,
                    StartMs = schedule.StartUtcMs,
                    StopMs = schedule.EndUtcMs,
                    LeadMinutes = schedule.LeadMinutes,
                    CreatedAt = createdAt,
                }, token).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(schedule.LogoUrl))
                {
                    await using var logo = conn.Command("""
                        INSERT INTO windows_reminder_extensions (reminderId, logoUrl)
                        VALUES ($id, $logo)
                        ON CONFLICT(reminderId) DO UPDATE SET logoUrl = excluded.logoUrl;
                        """).Bind("$id", reminderId).Bind("$logo", schedule.LogoUrl);
                    await logo.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                return schedule with { Id = reminderId, CreatedAtUtcMs = createdAt };
            }

            var recordingId = await RecordingDao.UpsertAsync(conn, new RecordingEntity
            {
                ProfileId = profileId,
                SourceId = channel.SourceId,
                ChannelId = channel.ChannelId,
                ChannelName = schedule.ChannelName,
                ChannelIconUrl = channel.LogoUrl ?? schedule.LogoUrl,
                EpgChannelId = channel.EpgChannelId,
                StreamUrl = channel.StreamUrl,
                Title = schedule.Title,
                ProgrammeStartMs = schedule.StartUtcMs,
                ProgrammeStopMs = schedule.EndUtcMs,
                StartMs = schedule.StartUtcMs,
                StopMs = schedule.EndUtcMs,
                Status = RecordingStatus.Scheduled,
                Failure = RecordingFailure.None,
                CreatedAt = createdAt,
                UpdatedAt = createdAt,
            }, token).ConfigureAwait(false);

            await using var extension = conn.Command("""
                INSERT INTO windows_recording_extensions (recordingId, channelKey, leadMinutes)
                VALUES ($id, $key, $lead)
                ON CONFLICT(recordingId) DO UPDATE SET
                    channelKey = excluded.channelKey,
                    leadMinutes = excluded.leadMinutes;
                """).Bind("$id", recordingId).Bind("$key", schedule.ChannelKey).Bind("$lead", schedule.LeadMinutes);
            await extension.ExecuteNonQueryAsync(token).ConfigureAwait(false);

            return schedule with { Id = -recordingId, CreatedAtUtcMs = createdAt };
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RecordingSchedule>> ListAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var reminders = await ReminderDao.AllAsync(connection, ct).ConfigureAwait(false);
        var result = new List<RecordingSchedule>(reminders.Count);
        foreach (var reminder in reminders)
        {
            result.Add(new RecordingSchedule(
                reminder.Id,
                await MobileRecordingResolve.ChannelKeyForReminderAsync(connection, reminder, ct).ConfigureAwait(false),
                reminder.ChannelName,
                reminder.Title,
                reminder.StartMs,
                reminder.StopMs,
                await ReadReminderLogoAsync(connection, reminder.Id, ct).ConfigureAwait(false),
                reminder.CreatedAt,
                Capture: false,
                reminder.LeadMinutes));
        }

        var captures = new List<RecordingEntity>();
        await using (var command = connection.Command("""
            SELECT * FROM recordings WHERE ruleId IS NULL ORDER BY startMs;
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                captures.Add(MobileMappers.MapRecording(reader));
            }
        }

        foreach (var capture in captures)
        {
            var channelKey = await ReadRecordingChannelKeyAsync(connection, capture, ct).ConfigureAwait(false);
            result.Add(new RecordingSchedule(
                -capture.Id,
                channelKey,
                capture.ChannelName,
                capture.Title,
                capture.StartMs,
                capture.StopMs,
                capture.ChannelIconUrl,
                capture.CreatedAt,
                Capture: true,
                await ReadLeadMinutesAsync(connection, capture.Id, ct).ConfigureAwait(false)));
        }

        return result.OrderBy(s => s.StartUtcMs).ThenBy(s => s.Id).ToArray();
    }

    public async Task RemoveAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            if (id < 0)
            {
                await RecordingDao.DeleteAsync(conn, new RecordingEntity { Id = -id }, token).ConfigureAwait(false);
            }
            else
            {
                await ReminderDao.DeleteAsync(conn, id, token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    private static async Task<string?> ReadReminderLogoAsync(SqliteConnection connection, long reminderId, CancellationToken ct)
    {
        await using var command = connection.Command("""
            SELECT logoUrl FROM windows_reminder_extensions WHERE reminderId = $id;
            """).Bind("$id", reminderId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string> ReadRecordingChannelKeyAsync(
        SqliteConnection connection,
        RecordingEntity capture,
        CancellationToken ct)
    {
        await using var command = connection.Command("""
            SELECT channelKey FROM windows_recording_extensions WHERE recordingId = $id;
            """).Bind("$id", capture.Id);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (value is not null and not DBNull && Convert.ToString(value) is { Length: > 0 } stored)
        {
            return stored;
        }

        return await MobileRecordingResolve.ChannelKeyForAsync(connection, capture, ct).ConfigureAwait(false);
    }

    private static async Task<int> ReadLeadMinutesAsync(SqliteConnection connection, long recordingId, CancellationToken ct)
    {
        await using var command = connection.Command("""
            SELECT leadMinutes FROM windows_recording_extensions WHERE recordingId = $id;
            """).Bind("$id", recordingId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? 5 : Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    }
}
