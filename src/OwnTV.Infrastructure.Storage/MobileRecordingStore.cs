using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Core.Recording;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IRecordingStore" /> + <see cref="IReminderFireStore" /> on the Room
/// recordings model (Wave 5). A one-off capture schedule and its recording are the same Room row
/// (status Scheduled → Recording → Completed/Failed); the unified schedule id exposed by
/// <see cref="MobileRecordingScheduleStore" /> is the negated recording row id, decoded here.
/// Rule-based recordings (future UI) link via <c>ruleId</c>. Exact Windows state, free-text error
/// and channel key live in <c>windows_recording_extensions</c>; the Room <c>failure</c> enum is
/// mapped from the error code prefix. Deleting rows never deletes local files.
/// </summary>
public sealed class MobileRecordingStore(MobileDatabase database) : IRecordingStore, IReminderFireStore
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<IReadOnlyList<LocalRecording>> ListAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var entities = new List<RecordingEntity>();
        await using (var command = connection.Command("""
            SELECT * FROM recordings WHERE status <> 'SCHEDULED' ORDER BY startMs DESC, id DESC;
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                entities.Add(MobileMappers.MapRecording(reader));
            }
        }

        var result = new List<LocalRecording>(entities.Count);
        foreach (var entity in entities)
        {
            result.Add(await ToLocalRecordingAsync(connection, entity, ct).ConfigureAwait(false));
        }

        return result;
    }

    public async Task<LocalRecording?> GetByScheduleAsync(long scheduleId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await GetByScheduleCoreAsync(connection, scheduleId, ct).ConfigureAwait(false);
    }

    public async Task<LocalRecording> AddAsync(LocalRecording recording, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            // Unified capture-schedule row: the recordings row IS the schedule; update it in place.
            if (recording.ScheduleId < 0)
            {
                var existing = await RecordingDao.GetByIdAsync(conn, -recording.ScheduleId, token).ConfigureAwait(false);
                if (existing is not null)
                {
                    ApplyLocalState(existing, recording);
                    await RecordingDao.UpdateAsync(conn, existing, token).ConfigureAwait(false);
                    await UpsertExtensionAsync(conn, existing.Id, recording, token).ConfigureAwait(false);
                    return recording with { Id = existing.Id };
                }
            }

            var profileId = await MobileRecordingResolve.ProfileIdAsync(conn, token).ConfigureAwait(false);
            var channel = await MobileRecordingResolve.ChannelAsync(conn, recording.ChannelKey, token).ConfigureAwait(false);
            var entity = new RecordingEntity
            {
                ProfileId = profileId,
                SourceId = channel.SourceId,
                ChannelId = channel.ChannelId,
                ChannelName = recording.ChannelName,
                ChannelIconUrl = channel.LogoUrl,
                EpgChannelId = channel.EpgChannelId,
                StreamUrl = channel.StreamUrl,
                Title = recording.Title,
                ProgrammeStartMs = recording.StartUtcMs,
                ProgrammeStopMs = recording.EndUtcMs,
                StartMs = recording.StartUtcMs,
                StopMs = recording.EndUtcMs,
                Status = ToRoomStatus(recording.State),
                Failure = ToRoomFailure(recording.Error),
                FilePath = string.IsNullOrEmpty(recording.TargetPath) ? null : recording.TargetPath,
                Bytes = recording.Bytes,
                StartedAt = recording.State == LocalRecordingState.Recording ? recording.UpdatedAtUtcMs : null,
                EndedAt = recording.State is LocalRecordingState.Completed or LocalRecordingState.Failed or LocalRecordingState.Refused
                    ? recording.UpdatedAtUtcMs
                    : null,
                RuleId = recording.ScheduleId > 0 ? recording.ScheduleId : null,
                CreatedAt = recording.UpdatedAtUtcMs,
                UpdatedAt = recording.UpdatedAtUtcMs,
            };
            var id = await RecordingDao.UpsertAsync(conn, entity, token).ConfigureAwait(false);
            await UpsertExtensionAsync(conn, id, recording, token).ConfigureAwait(false);
            return recording with { Id = id };
        }, ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(LocalRecording recording, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var existing = await RecordingDao.GetByIdAsync(conn, recording.Id, token).ConfigureAwait(false);
            if (existing is null)
            {
                return;
            }

            ApplyLocalState(existing, recording);
            await RecordingDao.UpdateAsync(conn, existing, token).ConfigureAwait(false);
            await UpsertExtensionAsync(conn, existing.Id, recording, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<bool> MarkOnceAsync(long scheduleId, long firedAtUtcMs, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            INSERT OR IGNORE INTO windows_reminder_fired (scheduleId, firedAtMs) VALUES ($id, $at);
            """).Bind("$id", scheduleId).Bind("$at", firedAtUtcMs);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    internal static async Task<LocalRecording?> GetByScheduleCoreAsync(
        SqliteConnection connection,
        long scheduleId,
        CancellationToken ct)
    {
        RecordingEntity? entity;
        if (scheduleId < 0)
        {
            entity = await RecordingDao.GetByIdAsync(connection, -scheduleId, ct).ConfigureAwait(false);
            // A not-yet-started capture schedule is not a recording yet: the engine checks
            // GetByScheduleAsync for existence before starting, exactly like the legacy split tables.
            if (entity is { Status: RecordingStatus.Scheduled })
            {
                entity = null;
            }
        }
        else
        {
            await using var command = connection.Command("""
                SELECT id FROM recordings WHERE ruleId = $rule ORDER BY id DESC LIMIT 1;
                """).Bind("$rule", scheduleId);
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            entity = value is null or DBNull
                ? null
                : await RecordingDao.GetByIdAsync(connection, Convert.ToInt64(value, CultureInfo.InvariantCulture), ct)
                    .ConfigureAwait(false);
        }

        return entity is null ? null : await ToLocalRecordingAsync(connection, entity, ct).ConfigureAwait(false);
    }

    internal static async Task<LocalRecording> ToLocalRecordingAsync(
        SqliteConnection connection,
        RecordingEntity entity,
        CancellationToken ct)
    {
        var (channelKey, error, state) = await ReadExtensionAsync(connection, entity.Id, ct).ConfigureAwait(false);
        var scheduleId = entity.RuleId ?? -entity.Id;
        var resolvedChannelKey = !string.IsNullOrEmpty(channelKey)
            ? channelKey
            : await MobileRecordingResolve.ChannelKeyForAsync(connection, entity, ct).ConfigureAwait(false);
        return new LocalRecording(
            entity.Id,
            scheduleId,
            resolvedChannelKey,
            entity.ChannelName,
            entity.Title,
            entity.FilePath ?? string.Empty,
            state ?? FromRoomStatus(entity.Status),
            entity.StartMs,
            entity.StopMs,
            entity.Bytes,
            error ?? (entity.Failure == RecordingFailure.None ? null : entity.Failure.ToString()),
            entity.UpdatedAt);
    }

    private static void ApplyLocalState(RecordingEntity entity, LocalRecording recording)
    {
        entity.Status = ToRoomStatus(recording.State);
        entity.Failure = ToRoomFailure(recording.Error);
        entity.Bytes = recording.Bytes;
        entity.UpdatedAt = recording.UpdatedAtUtcMs;
        if (!string.IsNullOrEmpty(recording.TargetPath))
        {
            entity.FilePath = recording.TargetPath;
        }

        if (recording.State == LocalRecordingState.Recording)
        {
            entity.StartedAt ??= recording.UpdatedAtUtcMs;
        }
        else if (recording.State is LocalRecordingState.Completed or LocalRecordingState.Failed or LocalRecordingState.Refused)
        {
            entity.EndedAt = recording.UpdatedAtUtcMs;
        }
    }

    private static async Task UpsertExtensionAsync(
        SqliteConnection connection,
        long recordingId,
        LocalRecording recording,
        CancellationToken ct)
    {
        await using var command = connection.Command("""
            INSERT INTO windows_recording_extensions (recordingId, channelKey, errorText, state, leadMinutes)
            VALUES ($id, $key, $error, $state, NULL)
            ON CONFLICT(recordingId) DO UPDATE SET
                channelKey = excluded.channelKey,
                errorText = excluded.errorText,
                state = excluded.state;
            """).Bind("$id", recordingId)
            .Bind("$key", recording.ChannelKey)
            .Bind("$error", recording.Error)
            .Bind("$state", (int)recording.State);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<(string ChannelKey, string? Error, LocalRecordingState? State)> ReadExtensionAsync(
        SqliteConnection connection,
        long recordingId,
        CancellationToken ct)
    {
        await using var command = connection.Command("""
            SELECT channelKey, errorText, state FROM windows_recording_extensions WHERE recordingId = $id;
            """).Bind("$id", recordingId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return (string.Empty, null, null);
        }

        return (
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : (LocalRecordingState)reader.GetInt32(2));
    }

    internal static RecordingStatus ToRoomStatus(LocalRecordingState state) => state switch
    {
        LocalRecordingState.Recording => RecordingStatus.Recording,
        LocalRecordingState.Completed => RecordingStatus.Completed,
        LocalRecordingState.Failed => RecordingStatus.Failed,
        LocalRecordingState.Refused => RecordingStatus.Failed, // exact state preserved in extension
        _ => RecordingStatus.Scheduled,
    };

    internal static LocalRecordingState FromRoomStatus(RecordingStatus status) => status switch
    {
        RecordingStatus.Recording => LocalRecordingState.Recording,
        RecordingStatus.Completed => LocalRecordingState.Completed,
        RecordingStatus.Failed => LocalRecordingState.Failed,
        RecordingStatus.Missed => LocalRecordingState.Failed,
        RecordingStatus.Cancelled => LocalRecordingState.Failed,
        _ => LocalRecordingState.Recording,
    };

    internal static RecordingFailure ToRoomFailure(string? error)
    {
        if (string.IsNullOrEmpty(error))
        {
            return RecordingFailure.None;
        }

        var code = error.Split('|')[0];
        return code switch
        {
            RecordingErrors.ChannelMissing => RecordingFailure.ChannelGone,
            RecordingErrors.Drm => RecordingFailure.DrmProtected,
            RecordingErrors.NoSpace => RecordingFailure.NoSpace,
            RecordingErrors.NotHttp => RecordingFailure.StreamUnavailable,
            RecordingErrors.ResolveFailed => RecordingFailure.Network,
            _ => RecordingFailure.Unknown,
        };
    }
}

/// <summary>Shared active-profile + channel resolution for the Mobile recording stores.</summary>
internal static class MobileRecordingResolve
{
    internal static async Task<long> ProfileIdAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using (var active = connection.Command("""
            SELECT `value` FROM windows_meta WHERE `key` = 'active_profile_id';
            """))
        {
            var value = await active.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (value is not null and not DBNull &&
                long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out var activeId))
            {
                await using var exists = connection.Command("SELECT COUNT(*) FROM profiles WHERE id = $id")
                    .Bind("$id", activeId);
                if (Convert.ToInt64(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0)
                {
                    return activeId;
                }
            }
        }

        await using var first = connection.Command("SELECT MIN(id) FROM profiles;");
        var firstValue = await first.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return firstValue is null or DBNull
            ? throw new InvalidOperationException("Cannot store recording data: no profile exists.")
            : Convert.ToInt64(firstValue, CultureInfo.InvariantCulture);
    }

    internal sealed record ResolvedChannel(long SourceId, long ChannelId, string? EpgChannelId, string StreamUrl, string? LogoUrl);

    /// <summary>Resolves "sourceId:nativeId" to the catalog channel row; unresolved → zeroes + native prefix.</summary>
    internal static async Task<ResolvedChannel> ChannelAsync(SqliteConnection connection, string channelKey, CancellationToken ct)
    {
        var (sourceId, nativeId) = ParseChannelKey(channelKey);
        if (sourceId > 0 && nativeId.Length > 0)
        {
            await using var command = connection.Command("""
                SELECT id, epgChannelId, streamUrl, logoUrl FROM channels
                WHERE sourceId = $source AND remoteId = $native LIMIT 1;
                """).Bind("$source", sourceId).Bind("$native", nativeId);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return new ResolvedChannel(
                    sourceId,
                    reader.GetInt64(0),
                    reader.IsDBNull(1) ? Prefix(nativeId) : reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3));
            }
        }

        return new ResolvedChannel(sourceId, 0, Prefix(nativeId), string.Empty, null);
    }

    internal static async Task<string> ChannelKeyForReminderAsync(SqliteConnection connection, ReminderEntity reminder, CancellationToken ct)
    {
        if (reminder.ChannelId > 0)
        {
            await using var command = connection.Command("""
                SELECT sourceId, remoteId FROM channels WHERE id = $id;
                """).Bind("$id", reminder.ChannelId);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return reader.GetInt64(0).ToString(CultureInfo.InvariantCulture) + ":" +
                       (reader.IsDBNull(1) ? reminder.EpgChannelId ?? string.Empty : reader.GetString(1));
            }
        }

        return reminder.EpgChannelId ?? string.Empty;
    }

    internal static async Task<string> ChannelKeyForAsync(SqliteConnection connection, RecordingEntity entity, CancellationToken ct)
    {
        if (entity.ChannelId > 0)
        {
            await using var command = connection.Command("""
                SELECT sourceId, remoteId FROM channels WHERE id = $id;
                """).Bind("$id", entity.ChannelId);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return reader.GetInt64(0).ToString(CultureInfo.InvariantCulture) + ":" +
                       (reader.IsDBNull(1) ? entity.EpgChannelId ?? string.Empty : reader.GetString(1));
            }
        }

        var epg = entity.EpgChannelId ?? string.Empty;
        return entity.SourceId.ToString(CultureInfo.InvariantCulture) + ":" + epg;
    }

    internal static (long SourceId, string NativeId) ParseChannelKey(string channelKey)
    {
        var separator = channelKey.IndexOf(':');
        if (separator <= 0 ||
            !long.TryParse(channelKey.AsSpan(0, separator), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sourceId))
        {
            return (0, channelKey);
        }

        return (sourceId, channelKey[(separator + 1)..]);
    }

    private static string Prefix(string nativeId)
    {
        var marker = nativeId.IndexOf('#');
        return marker > 0 ? nativeId[..marker] : nativeId;
    }
}
