using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Caches EPG programmes locally and records the last successful refresh.</summary>
public sealed class SqliteEpgStore(StorageDatabase database) : IEpgStore
{
    private const string LastUpdatedKey = "epg.lastUpdatedMs";
    private const long RetentionMs = 30L * 24 * 60 * 60 * 1000;

    private readonly StorageDatabase _database = database;

    public async Task<int> ApplyAsync(long sourceId, EpgBatch batch, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using var upsert = connection.CreateCommand();
        upsert.Transaction = (SqliteTransaction)transaction;
        upsert.CommandText = """
            INSERT INTO epg_programmes
                (channel_key, start_ms, end_ms, title, description, catchup_url, epg_source_id, fetched_at_ms)
            VALUES ($key, $start, $end, $title, $description, $catchup, $source, $fetched)
            ON CONFLICT (channel_key, start_ms) DO UPDATE SET
                end_ms = excluded.end_ms,
                title = excluded.title,
                description = excluded.description,
                catchup_url = excluded.catchup_url,
                epg_source_id = excluded.epg_source_id,
                fetched_at_ms = excluded.fetched_at_ms
            WHERE epg_programmes.fetched_at_ms <= excluded.fetched_at_ms;
            """;

        var source = upsert.Parameters.Add("$source", SqliteType.Integer);
        source.Value = sourceId;
        var fetched = upsert.Parameters.Add("$fetched", SqliteType.Integer);
        fetched.Value = batch.FetchedAtUtc.ToUnixTimeMilliseconds();
        var key = upsert.Parameters.Add("$key", SqliteType.Text);
        var start = upsert.Parameters.Add("$start", SqliteType.Integer);
        var end = upsert.Parameters.Add("$end", SqliteType.Integer);
        var title = upsert.Parameters.Add("$title", SqliteType.Text);
        var description = upsert.Parameters.Add("$description", SqliteType.Text);
        var catchup = upsert.Parameters.Add("$catchup", SqliteType.Text);

        var written = 0;
        foreach (var programme in batch.Programmes)
        {
            key.Value = programme.ChannelKey;
            start.Value = programme.StartUtc.ToUnixTimeMilliseconds();
            end.Value = programme.EndUtc.ToUnixTimeMilliseconds();
            title.Value = programme.Title;
            description.Value = (object?)programme.Description ?? DBNull.Value;
            catchup.Value = (object?)programme.CatchupUrl ?? DBNull.Value;
            written += await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var prune = connection.CreateCommand();
        prune.Transaction = (SqliteTransaction)transaction;
        prune.CommandText = "DELETE FROM epg_programmes WHERE end_ms < $cutoff;";
        prune.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - RetentionMs);
        await prune.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await using var stamp = connection.CreateCommand();
        stamp.Transaction = (SqliteTransaction)transaction;
        stamp.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        stamp.Parameters.AddWithValue("$key", LastUpdatedKey);
        stamp.Parameters.AddWithValue("$value", batch.FetchedAtUtc.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        await stamp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return written;
    }

    public async Task<DateTimeOffset?> LastUpdatedAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", LastUpdatedKey);

        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (value is null or DBNull ||
            !long.TryParse(value.ToString(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var ms))
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }
}
