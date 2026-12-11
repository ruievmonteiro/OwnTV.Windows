using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IWatchHistoryStore" />: live-TV recents with denormalized
/// name/category/logo snapshots, mirroring the legacy store semantics on
/// <c>windows_watch_history</c> (migration v3). Room <c>watch_history</c> is profile-scoped and
/// catalog-joined; this port is global and snapshot-based, so the Windows table preserves its
/// contract exactly. Full Room-native history (with <c>HistoryDao</c>) remains Wave 3.
/// </summary>
public sealed class MobileWatchHistoryStore(MobileDatabase database) : IWatchHistoryStore
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task RecordAsync(
        Channel channel,
        string? category,
        DateTimeOffset watchedAtUtc,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await using var command = conn.Command("""
                INSERT INTO windows_watch_history (channelKey, name, category, logoUrl, watchedAtMs)
                VALUES ($key, $name, $category, $logo, $watched)
                ON CONFLICT (channelKey) DO UPDATE SET
                    name = excluded.name,
                    category = excluded.category,
                    logoUrl = excluded.logoUrl,
                    watchedAtMs = excluded.watchedAtMs;
                """).Bind("$key", Key(channel.Id))
                .Bind("$name", channel.Name)
                .Bind("$category", category)
                .Bind("$logo", channel.LogoUrl)
                .Bind("$watched", watchedAtUtc.ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WatchHistoryEntry>> ListAsync(int limit, CancellationToken ct = default)
    {
        var take = Math.Clamp(limit, 1, 500);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT channelKey, name, category, logoUrl, watchedAtMs
            FROM windows_watch_history
            ORDER BY watchedAtMs DESC
            LIMIT $limit;
            """).Bind("$limit", take);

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
        await ExecuteAsync(async (conn, token) =>
        {
            await using var command = conn.Command("DELETE FROM windows_watch_history WHERE channelKey = $key;")
                .Bind("$key", key);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await ExecuteAsync(async (conn, token) =>
        {
            await using var command = conn.Command("DELETE FROM windows_watch_history;");
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async Task ExecuteAsync(Func<SqliteConnection, CancellationToken, Task> body, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, body, ct).ConfigureAwait(false);
    }

    private static string Key(ChannelId id) => string.Concat(
        id.SourceId.ToString(CultureInfo.InvariantCulture),
        ":",
        id.NativeId);
}
