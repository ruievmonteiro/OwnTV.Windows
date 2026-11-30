using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Recent channels opened in the player, kept locally (never synced).</summary>
public sealed class SqliteWatchHistory(StorageDatabase database) : IWatchHistoryStore
{
    private readonly StorageDatabase _database = database;

    public async Task RecordAsync(
        Channel channel,
        string? category,
        DateTimeOffset watchedAtUtc,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channel);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO watch_history (channel_key, name, category, logo_url, watched_at_ms)
            VALUES ($key, $name, $category, $logo, $watched)
            ON CONFLICT (channel_key) DO UPDATE SET
                name = excluded.name,
                category = excluded.category,
                logo_url = excluded.logo_url,
                watched_at_ms = excluded.watched_at_ms;
            """;
        command.Parameters.AddWithValue("$key", Key(channel.Id));
        command.Parameters.AddWithValue("$name", channel.Name);
        command.Parameters.AddWithValue("$category", (object?)category ?? DBNull.Value);
        command.Parameters.AddWithValue("$logo", (object?)channel.LogoUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$watched", watchedAtUtc.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WatchHistoryEntry>> ListAsync(int limit, CancellationToken ct = default)
    {
        var take = Math.Clamp(limit, 1, 500);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT channel_key, name, category, logo_url, watched_at_ms
            FROM watch_history
            ORDER BY watched_at_ms DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", take);

        var items = new List<WatchHistoryEntry>(take);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(new WatchHistoryEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4))));
        }

        return items;
    }

    public async Task RemoveAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM watch_history WHERE channel_key = $key;";
        command.Parameters.AddWithValue("$key", key);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM watch_history;";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string Key(ChannelId id) => string.Concat(
        id.SourceId.ToString(CultureInfo.InvariantCulture),
        ":",
        id.NativeId);
}
