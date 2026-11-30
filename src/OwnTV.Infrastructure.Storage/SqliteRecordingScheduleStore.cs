using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Programme reminders kept alongside the rest of the local data.</summary>
public sealed class SqliteRecordingScheduleStore(StorageDatabase database) : IRecordingScheduleStore
{
    private readonly StorageDatabase _database = database;

    public async Task<RecordingSchedule> AddAsync(RecordingSchedule schedule, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO recording_schedules
                (channel_key, channel_name, title, start_utc_ms, end_utc_ms, logo_url,
                 created_at_utc_ms, capture, lead_minutes)
            VALUES ($key, $channel, $title, $start, $end, $logo, $created, $capture, $lead);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$key", schedule.ChannelKey);
        command.Parameters.AddWithValue("$channel", schedule.ChannelName);
        command.Parameters.AddWithValue("$title", schedule.Title);
        command.Parameters.AddWithValue("$start", schedule.StartUtcMs);
        command.Parameters.AddWithValue("$end", schedule.EndUtcMs);
        command.Parameters.AddWithValue("$logo", (object?)schedule.LogoUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$created", schedule.CreatedAtUtcMs);
        command.Parameters.AddWithValue("$capture", schedule.Capture ? 1 : 0);
        command.Parameters.AddWithValue("$lead", schedule.LeadMinutes);
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false));
        return schedule with { Id = id };
    }

    public async Task<IReadOnlyList<RecordingSchedule>> ListAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, channel_key, channel_name, title, start_utc_ms, end_utc_ms, logo_url,
                   created_at_utc_ms, capture, lead_minutes
            FROM recording_schedules
            ORDER BY start_utc_ms;
            """;

        var items = new List<RecordingSchedule>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new RecordingSchedule(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetInt64(7),
                reader.GetInt32(8) != 0,
                reader.GetInt32(9)));
        }

        return items;
    }

    public async Task RemoveAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM recording_schedules WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
