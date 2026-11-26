using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Connection test results stored in the shared key/value settings table.</summary>
public sealed class SqliteSourceConnectionTestStore(StorageDatabase database) : ISourceConnectionTestStore
{
    private const string LimitPrefix = "source.connection.limit.";
    private const string ProbedPrefix = "source.connection.probed.";
    private const string AtLeastPrefix = "source.connection.atLeast.";
    private const string IgnorePrefix = "source.connection.ignore.";

    private readonly StorageDatabase _database = database;

    public async Task<ConnectionLimitInfo> LoadAsync(long sourceId, CancellationToken ct = default)
    {
        var id = Key(sourceId);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT key, value FROM settings
             WHERE key IN ($limit, $probed, $atLeast, $ignore);
            """;
        command.Parameters.AddWithValue("$limit", LimitPrefix + id);
        command.Parameters.AddWithValue("$probed", ProbedPrefix + id);
        command.Parameters.AddWithValue("$atLeast", AtLeastPrefix + id);
        command.Parameters.AddWithValue("$ignore", IgnorePrefix + id);

        var streams = 0;
        DateTimeOffset? probed = null;
        var atLeast = false;
        var ignore = false;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = reader.GetString(0);
            var value = reader.GetString(1);
            if (key == LimitPrefix + id)
            {
                streams = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 0;
            }
            else if (key == ProbedPrefix + id)
            {
                probed = long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                    : null;
            }
            else if (key == AtLeastPrefix + id)
            {
                atLeast = bool.TryParse(value, out var parsed) && parsed;
            }
            else
            {
                ignore = bool.TryParse(value, out var parsed) && parsed;
            }
        }

        return new ConnectionLimitInfo(streams, probed, atLeast, ignore);
    }

    public async Task SaveAsync(long sourceId, ConnectionLimitInfo info, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        var id = Key(sourceId);
        var probed = info.MeasuredAtUtc?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
                     ?? string.Empty;
        await UpsertAsync(LimitPrefix + id, info.Streams.ToString(CultureInfo.InvariantCulture), ct)
            .ConfigureAwait(false);
        await UpsertAsync(ProbedPrefix + id, probed, ct).ConfigureAwait(false);
        await UpsertAsync(AtLeastPrefix + id, info.AtLeast.ToString(), ct).ConfigureAwait(false);
        await UpsertAsync(IgnorePrefix + id, info.Ignore.ToString(), ct).ConfigureAwait(false);
    }

    public async Task RemoveSourceAsync(long sourceId, CancellationToken ct = default)
    {
        var id = Key(sourceId);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM settings
             WHERE key IN ($limit, $probed, $atLeast, $ignore);
            """;
        command.Parameters.AddWithValue("$limit", LimitPrefix + id);
        command.Parameters.AddWithValue("$probed", ProbedPrefix + id);
        command.Parameters.AddWithValue("$atLeast", AtLeastPrefix + id);
        command.Parameters.AddWithValue("$ignore", IgnorePrefix + id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string Key(long sourceId) =>
        sourceId.ToString(CultureInfo.InvariantCulture);

    private async Task UpsertAsync(string key, string value, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
