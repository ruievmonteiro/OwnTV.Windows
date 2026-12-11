using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>ReminderDao</c>: programme reminders, per profile. Flow-returning Room methods are
/// exposed as snapshot reads here: WPF has no Room <c>Flow</c>, so observing is a consumer concern
/// while the SQL and projection stay identical.
/// </summary>
public static class ReminderDao
{
    private const string Columns =
        "`id`, `profileId`, `channelId`, `channelName`, `epgChannelId`, `title`, `startMs`, `stopMs`, " +
        "`leadMinutes`, `createdAt`";

    public static async Task<long> UpsertAsync(SqliteConnection connection, ReminderEntity reminder, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reminder);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO programme_reminders ({Columns}) VALUES ($id, $profileId, $channelId, $channelName, $epgChannelId, $title, $startMs, $stopMs, $leadMinutes, $createdAt)")
            .Bind("$id", reminder.Id == 0 ? null : reminder.Id)
            .Bind("$profileId", reminder.ProfileId)
            .Bind("$channelId", reminder.ChannelId)
            .Bind("$channelName", reminder.ChannelName)
            .Bind("$epgChannelId", reminder.EpgChannelId)
            .Bind("$title", reminder.Title)
            .Bind("$startMs", reminder.StartMs)
            .Bind("$stopMs", reminder.StopMs)
            .Bind("$leadMinutes", reminder.LeadMinutes)
            .Bind("$createdAt", reminder.CreatedAt);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task DeleteAsync(SqliteConnection connection, long id, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM programme_reminders WHERE id = $id")
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<ReminderEntity?> GetByIdAsync(SqliteConnection connection, long id, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM programme_reminders WHERE id = $id")
            .Bind("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapReminder(reader) : null;
    }

    public static async Task<List<ReminderEntity>> ObserveForProfileAsync(
        SqliteConnection connection,
        long profileId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM programme_reminders WHERE profileId = $profileId ORDER BY startMs ASC")
            .Bind("$profileId", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ReminderEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapReminder(reader));
        }

        return rows;
    }

    /// <summary>Every profile's reminders — the query behind both <c>all</c> and <c>observeAll</c>.</summary>
    public static async Task<List<ReminderEntity>> AllAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM programme_reminders ORDER BY startMs ASC");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ReminderEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapReminder(reader));
        }

        return rows;
    }

    public static Task<List<ReminderEntity>> ObserveAllAsync(SqliteConnection connection, CancellationToken ct = default) =>
        AllAsync(connection, ct);

    public static async Task<int> DeleteEndedAsync(SqliteConnection connection, long now, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM programme_reminders WHERE stopMs <= $now")
            .Bind("$now", now);
        return await command.ExecuteCountAsync(ct).ConfigureAwait(false);
    }
}
