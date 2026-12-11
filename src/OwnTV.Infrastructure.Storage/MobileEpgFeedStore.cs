using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.F2;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IEpgFeedStore" /> on the Windows-only <c>windows_epg_feeds</c>
/// registry (migration v5). Semantics mirror the legacy store exactly: negative synthetic feed
/// ids (never colliding with catalog sources), sort-order = guide priority, programmes and
/// channel-directory rows keyed by the feed id in Room <c>epg_programmes</c>/<c>epg_channels</c>,
/// and JSON merge remapping of negative source ids across both tables. Programme data itself
/// lives in the Room model; this store owns only feed configuration and lifecycle.
/// </summary>
public sealed class MobileEpgFeedStore(MobileDatabase database) : IEpgFeedStore
{
    private const string SelectColumns =
        "id, name, url, userAgent, lastSyncMs, lastError, sourceId FROM windows_epg_feeds";

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<IReadOnlyList<EpgFeed>> ListAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command(
            $"SELECT {SelectColumns} ORDER BY sortOrder, id;");
        var result = new List<EpgFeed>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(Read(reader));
        }

        return result;
    }

    public async Task<EpgFeed?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command(
            $"SELECT {SelectColumns} WHERE id = $id;").Bind("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task<EpgFeed> AddAsync(
        string name,
        string url,
        string? userAgent,
        long? sourceId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var next = await NextIdAsync(conn, token).ConfigureAwait(false);
            var order = await NextOrderAsync(conn, token).ConfigureAwait(false);
            await using var command = conn.Command("""
                INSERT INTO windows_epg_feeds (id, name, url, userAgent, sourceId, sortOrder)
                VALUES ($id, $name, $url, $ua, $src, $order);
                """).Bind("$id", next)
                .Bind("$name", name.Trim())
                .Bind("$url", url.Trim())
                .Bind("$ua", string.IsNullOrWhiteSpace(userAgent) ? null : userAgent.Trim())
                .Bind("$src", sourceId)
                .Bind("$order", order);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            return new EpgFeed(next, name.Trim(), url.Trim(), userAgent?.Trim(), SourceId: sourceId);
        }, ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(EpgFeed feed, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(feed);
        await ExecuteAsync(async (conn, token) =>
        {
            await using var command = conn.Command("""
                UPDATE windows_epg_feeds
                   SET name = $name, url = $url, userAgent = $ua, sourceId = $src,
                       lastSyncMs = $at, lastError = $err
                 WHERE id = $id;
                """).Bind("$id", feed.Id)
                .Bind("$name", feed.Name)
                .Bind("$url", feed.Url)
                .Bind("$ua", feed.UserAgent)
                .Bind("$src", feed.SourceId)
                .Bind("$at", feed.LastSyncAtMs)
                .Bind("$err", feed.LastError);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task RemoveAsync(long id, CancellationToken ct = default)
    {
        await ExecuteAsync(async (conn, token) =>
        {
            await DeleteProgrammesAndChannelsAsync(conn, id, token).ConfigureAwait(false);
            await using var deleteFeed = conn.Command("DELETE FROM windows_epg_feeds WHERE id = $id;")
                .Bind("$id", id);
            await deleteFeed.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public Task LinkAsync(long id, long? sourceId, CancellationToken ct = default) =>
        ExecuteAsync(async (conn, token) =>
        {
            await using var command = conn.Command("UPDATE windows_epg_feeds SET sourceId = $src WHERE id = $id;")
                .Bind("$id", id).Bind("$src", sourceId);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct);

    /// <summary>Drops a feed's cached programmes (and its channel-directory rows) without removing the feed.</summary>
    public Task RemoveProgrammesAsync(long id, CancellationToken ct = default) =>
        ExecuteAsync(async (conn, token) =>
        {
            await DeleteProgrammesAndChannelsAsync(conn, id, token).ConfigureAwait(false);
        }, ct);

    /// <summary>Removes the feeds a playlist registered, together with their programmes.</summary>
    public Task RemoveBySourceAsync(long sourceId, CancellationToken ct = default) =>
        RemoveLinkedAsync("sourceId = $src", sourceId, ct);

    /// <summary>Removes every playlist-registered feed; manually added feeds stay.</summary>
    public Task RemoveAllLinkedAsync(CancellationToken ct = default) =>
        RemoveLinkedAsync("sourceId IS NOT NULL", null, ct);

    public Task MarkAsync(long id, long atMs, string? error, CancellationToken ct = default) =>
        ExecuteAsync(async (conn, token) =>
        {
            await using var command = conn.Command("""
                UPDATE windows_epg_feeds SET lastSyncMs = $at, lastError = $err WHERE id = $id;
                """).Bind("$id", id).Bind("$at", atMs).Bind("$err", error);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct);

    public Task MarkErrorAsync(long id, string? error, CancellationToken ct = default) =>
        ExecuteAsync(async (conn, token) =>
        {
            await using var command = conn.Command("""
                UPDATE windows_epg_feeds SET lastError = $err WHERE id = $id;
                """).Bind("$id", id).Bind("$err", error);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct);

    public async Task<bool> MoveAsync(long id, bool up, CancellationToken ct = default)
    {
        var feeds = await ListAsync(ct).ConfigureAwait(false);
        var moved = EpgFeedMerger.Move(feeds, id, up);
        if (moved is null)
        {
            return false;
        }

        await ExecuteAsync(async (conn, token) =>
        {
            await ReplaceAsync(conn, moved, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<string> ExportJsonAsync(CancellationToken ct = default) =>
        EpgFeedJson.Write(await ListAsync(ct).ConfigureAwait(false));

    public async Task<IReadOnlyDictionary<long, long>> MergeJsonAsync(string? raw, CancellationToken ct = default)
    {
        var incoming = EpgFeedJson.Parse(raw);
        if (incoming.Count == 0) return new Dictionary<long, long>();

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var existing = await ReadAllAsync(conn, token).ConfigureAwait(false);
            var next = await NextIdAsync(conn, token).ConfigureAwait(false);
            var merged = EpgFeedMerger.Merge(existing, incoming, next);
            var remap = merged.Feeds.ToDictionary(feed => feed.Id, feed => feed.Id);

            var negativeSourceIds = new List<long>();
            foreach (var table in new[] { "epg_programmes", "epg_channels" })
            {
                await using var links = conn.Command(
                    $"SELECT sourceId FROM {table} WHERE sourceId < 0 GROUP BY sourceId;");
                await using var reader = await links.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    negativeSourceIds.Add(reader.GetInt64(0));
                }
            }

            foreach (var old in negativeSourceIds.Distinct())
            {
                if (merged.IdMap.TryGetValue(old, out var mapped))
                {
                    remap[old] = mapped;
                }
            }

            await ReplaceAsync(conn, merged.Feeds, token).ConfigureAwait(false);
            foreach (var (old, mapped) in remap)
            {
                if (old == mapped) continue;
                foreach (var table in new[] { "epg_programmes", "epg_channels" })
                {
                    await using var update = conn.Command(
                        $"UPDATE {table} SET sourceId = $new WHERE sourceId = $old;")
                        .Bind("$new", mapped).Bind("$old", old);
                    await update.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }

            return merged.IdMap;
        }, ct).ConfigureAwait(false);
    }

    private async Task RemoveLinkedAsync(string where, long? sourceId, CancellationToken ct)
    {
        await ExecuteAsync(async (conn, token) =>
        {
            foreach (var table in new[] { "epg_programmes", "epg_channels" })
            {
                var sql = $"DELETE FROM {table} WHERE sourceId IN (SELECT id FROM windows_epg_feeds WHERE {where});";
                await using var deleteProgrammes = conn.Command(sql);
                if (sourceId is not null)
                {
                    deleteProgrammes.Parameters.AddWithValue("$src", sourceId.Value);
                }

                await deleteProgrammes.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            await using var deleteFeeds = conn.Command($"DELETE FROM windows_epg_feeds WHERE {where};");
            if (sourceId is not null)
            {
                deleteFeeds.Parameters.AddWithValue("$src", sourceId.Value);
            }

            await deleteFeeds.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private static async Task DeleteProgrammesAndChannelsAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct)
    {
        foreach (var table in new[] { "epg_programmes", "epg_channels" })
        {
            await using var delete = connection.Command(
                $"DELETE FROM {table} WHERE sourceId = $id;").Bind("$id", sourceId);
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task ReplaceAsync(
        SqliteConnection connection,
        IReadOnlyList<EpgFeed> feeds,
        CancellationToken ct)
    {
        await using (var delete = connection.Command("DELETE FROM windows_epg_feeds;"))
        {
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        for (var i = 0; i < feeds.Count; i++)
        {
            var feed = feeds[i];
            await using var insert = connection.Command("""
                INSERT INTO windows_epg_feeds (id, name, url, userAgent, sourceId, lastSyncMs, lastError, sortOrder)
                VALUES ($id, $name, $url, $ua, $src, $at, $err, $order);
                """).Bind("$id", feed.Id)
                .Bind("$name", feed.Name)
                .Bind("$url", feed.Url)
                .Bind("$ua", feed.UserAgent)
                .Bind("$src", feed.SourceId)
                .Bind("$at", feed.LastSyncAtMs)
                .Bind("$err", feed.LastError)
                .Bind("$order", i);
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task ExecuteAsync(Func<SqliteConnection, CancellationToken, Task> body, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, body, ct).ConfigureAwait(false);
    }

    private static async Task<List<EpgFeed>> ReadAllAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.Command(
            $"SELECT {SelectColumns} ORDER BY sortOrder, id;");
        var result = new List<EpgFeed>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(Read(reader));
        }

        return result;
    }

    private static EpgFeed Read(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetInt64(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetInt64(6));

    private static async Task<long> NextIdAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.Command("SELECT MIN(id) FROM windows_epg_feeds;");
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? -1 : Convert.ToInt64(value, CultureInfo.InvariantCulture) - 1;
    }

    private static async Task<int> NextOrderAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.Command("SELECT COALESCE(MAX(sortOrder), -1) + 1 FROM windows_epg_feeds;");
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }
}
