using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Local capture state and the one-shot reminder fire log.</summary>
public sealed class SqliteRecordingStore(StorageDatabase database) : IRecordingStore, IReminderFireStore
{
    private readonly StorageDatabase _database = database;

    public async Task<IReadOnlyList<LocalRecording>> ListAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, schedule_id, channel_key, channel_name, title, target_path, state,
                   start_utc_ms, end_utc_ms, bytes, error, updated_at_utc_ms
            FROM local_recordings
            ORDER BY start_utc_ms DESC, id DESC;
            """;

        var result = new List<LocalRecording>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(Read(reader));
        }

        return result;
    }

    public async Task<LocalRecording?> GetByScheduleAsync(long scheduleId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, schedule_id, channel_key, channel_name, title, target_path, state,
                   start_utc_ms, end_utc_ms, bytes, error, updated_at_utc_ms
            FROM local_recordings WHERE schedule_id = $id;
            """;
        command.Parameters.AddWithValue("$id", scheduleId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task<LocalRecording> AddAsync(LocalRecording recording, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO local_recordings
                (schedule_id, channel_key, channel_name, title, target_path, state,
                 start_utc_ms, end_utc_ms, bytes, error, updated_at_utc_ms)
            VALUES ($schedule, $key, $channel, $title, $target, $state, $start, $end, $bytes, $error, $updated)
            RETURNING id;
            """;
        Add(command, recording);
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false));
        return recording with { Id = id };
    }

    public async Task UpdateAsync(LocalRecording recording, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE local_recordings
               SET state = $state, bytes = $bytes, error = $error, updated_at_utc_ms = $updated
             WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", recording.Id);
        command.Parameters.AddWithValue("$state", (int)recording.State);
        command.Parameters.AddWithValue("$bytes", recording.Bytes);
        command.Parameters.AddWithValue("$error", (object?)recording.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", recording.UpdatedAtUtcMs);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> MarkOnceAsync(long scheduleId, long firedAtUtcMs, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO reminder_fired (schedule_id, fired_at_utc_ms) VALUES ($id, $at);
            SELECT changes();
            """;
        command.Parameters.AddWithValue("$id", scheduleId);
        command.Parameters.AddWithValue("$at", firedAtUtcMs);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0;
    }

    private static void Add(SqliteCommand command, LocalRecording recording)
    {
        command.Parameters.AddWithValue("$schedule", recording.ScheduleId);
        command.Parameters.AddWithValue("$key", recording.ChannelKey);
        command.Parameters.AddWithValue("$channel", recording.ChannelName);
        command.Parameters.AddWithValue("$title", recording.Title);
        command.Parameters.AddWithValue("$target", recording.TargetPath);
        command.Parameters.AddWithValue("$state", (int)recording.State);
        command.Parameters.AddWithValue("$start", recording.StartUtcMs);
        command.Parameters.AddWithValue("$end", recording.EndUtcMs);
        command.Parameters.AddWithValue("$bytes", recording.Bytes);
        command.Parameters.AddWithValue("$error", (object?)recording.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", recording.UpdatedAtUtcMs);
    }

    private static LocalRecording Read(System.Data.Common.DbDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetInt64(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        (LocalRecordingState)reader.GetInt32(6),
        reader.GetInt64(7),
        reader.GetInt64(8),
        reader.GetInt64(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.GetInt64(11));
}
