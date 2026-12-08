using Microsoft.Data.Sqlite;
using OwnTV.Core.F2;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Ordered XMLTV feeds. Rows live in SQLite so guide reads can join them by negative source id;
/// the JSON text is the same list Core 1.0.72 carries in <c>sources.epgSources</c>.
/// </summary>
public sealed class SqliteEpgFeedStore(StorageDatabase database) : IEpgFeedStore
{
    private readonly StorageDatabase _database = database;

    public async Task<IReadOnlyList<EpgFeed>> ListAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, name, url, user_agent, last_sync_ms, last_error, source_id FROM epg_feeds ORDER BY sort_order, id;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<EpgFeed>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new EpgFeed(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetInt64(6)));
        }
        return result;
    }

    public async Task<EpgFeed?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, name, url, user_agent, last_sync_ms, last_error, source_id FROM epg_feeds WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new EpgFeed(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetInt64(6))
            : null;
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
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var next = await NextIdAsync(connection, transaction, ct).ConfigureAwait(false);
        var order = await NextOrderAsync(connection, transaction, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO epg_feeds (id, name, url, user_agent, source_id, sort_order)
            VALUES ($id, $name, $url, $ua, $src, $order);
            """;
        command.Parameters.AddWithValue("$id", next);
        command.Parameters.AddWithValue("$name", name.Trim());
        command.Parameters.AddWithValue("$url", url.Trim());
        command.Parameters.AddWithValue("$ua", string.IsNullOrWhiteSpace(userAgent) ? DBNull.Value : (object)userAgent.Trim());
        command.Parameters.AddWithValue("$src", (object?)sourceId ?? DBNull.Value);
        command.Parameters.AddWithValue("$order", order);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new EpgFeed(next, name.Trim(), url.Trim(), userAgent?.Trim(), SourceId: sourceId);
    }

    public async Task UpdateAsync(EpgFeed feed, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(feed);
        await ExecuteAsync(
            """
            UPDATE epg_feeds
               SET name = $name, url = $url, user_agent = $ua, source_id = $src,
                   last_sync_ms = $at, last_error = $err
             WHERE id = $id;
            """,
            command =>
            {
                command.Parameters.AddWithValue("$id", feed.Id);
                command.Parameters.AddWithValue("$name", feed.Name);
                command.Parameters.AddWithValue("$url", feed.Url);
                command.Parameters.AddWithValue("$ua", (object?)feed.UserAgent ?? DBNull.Value);
                command.Parameters.AddWithValue("$src", (object?)feed.SourceId ?? DBNull.Value);
                command.Parameters.AddWithValue("$at", (object?)feed.LastSyncAtMs ?? DBNull.Value);
                command.Parameters.AddWithValue("$err", (object?)feed.LastError ?? DBNull.Value);
            },
            ct).ConfigureAwait(false);
    }

    public async Task RemoveAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var deleteFeed = connection.CreateCommand();
        deleteFeed.Transaction = transaction;
        deleteFeed.CommandText = "DELETE FROM epg_feeds WHERE id = $id;";
        deleteFeed.Parameters.AddWithValue("$id", id);
        await deleteFeed.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await using var deleteProgrammes = connection.CreateCommand();
        deleteProgrammes.Transaction = transaction;
        deleteProgrammes.CommandText = "DELETE FROM epg_programmes WHERE epg_source_id = $id;";
        deleteProgrammes.Parameters.AddWithValue("$id", id);
        await deleteProgrammes.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task LinkAsync(long id, long? sourceId, CancellationToken ct = default) =>
        await ExecuteAsync(
            "UPDATE epg_feeds SET source_id = $src WHERE id = $id;",
            command =>
            {
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$src", (object?)sourceId ?? DBNull.Value);
            },
            ct).ConfigureAwait(false);

    /// <summary>Drops a feed's cached programmes without removing the feed itself.</summary>
    public async Task RemoveProgrammesAsync(long id, CancellationToken ct = default) =>
        await ExecuteAsync(
            "DELETE FROM epg_programmes WHERE epg_source_id = $id;",
            command => command.Parameters.AddWithValue("$id", id),
            ct).ConfigureAwait(false);

    /// <summary>Removes the feeds a playlist registered, together with their programmes.</summary>
    public async Task RemoveBySourceAsync(long sourceId, CancellationToken ct = default) =>
        await RemoveLinkedAsync(
            "source_id = $src",
            command => command.Parameters.AddWithValue("$src", sourceId),
            ct).ConfigureAwait(false);

    /// <summary>Removes every playlist-registered feed; manually added feeds stay.</summary>
    public async Task RemoveAllLinkedAsync(CancellationToken ct = default) =>
        await RemoveLinkedAsync("source_id IS NOT NULL", null, ct).ConfigureAwait(false);

    private async Task RemoveLinkedAsync(
        string where,
        Action<SqliteCommand>? configure,
        CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using var deleteProgrammes = connection.CreateCommand();
        deleteProgrammes.Transaction = transaction;
        deleteProgrammes.CommandText =
            $"DELETE FROM epg_programmes WHERE epg_source_id IN (SELECT id FROM epg_feeds WHERE {where});";
        configure?.Invoke(deleteProgrammes);
        await deleteProgrammes.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await using var deleteFeeds = connection.CreateCommand();
        deleteFeeds.Transaction = transaction;
        deleteFeeds.CommandText = $"DELETE FROM epg_feeds WHERE {where};";
        configure?.Invoke(deleteFeeds);
        await deleteFeeds.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task MarkAsync(long id, long atMs, string? error, CancellationToken ct = default)
    {
        await ExecuteAsync(
            "UPDATE epg_feeds SET last_sync_ms = $at, last_error = $err WHERE id = $id;",
            command =>
            {
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$at", atMs);
                command.Parameters.AddWithValue("$err", (object?)error ?? DBNull.Value);
            },
            ct).ConfigureAwait(false);
    }

    public async Task MarkErrorAsync(long id, string? error, CancellationToken ct = default)
    {
        await ExecuteAsync(
            "UPDATE epg_feeds SET last_error = $err WHERE id = $id;",
            command =>
            {
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$err", (object?)error ?? DBNull.Value);
            },
            ct).ConfigureAwait(false);
    }

    public async Task<bool> MoveAsync(long id, bool up, CancellationToken ct = default)
    {
        var feeds = await ListAsync(ct).ConfigureAwait(false);
        var moved = EpgFeedMerger.Move(feeds, id, up);
        if (moved is null)
        {
            return false;
        }
        await ReplaceAsync(moved, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<string> ExportJsonAsync(CancellationToken ct = default) =>
        EpgFeedJson.Write(await ListAsync(ct).ConfigureAwait(false));

    public async Task<IReadOnlyDictionary<long, long>> MergeJsonAsync(string? raw, CancellationToken ct = default)
    {
        var incoming = EpgFeedJson.Parse(raw);
        if (incoming.Count == 0) return new Dictionary<long, long>();
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var existing = await ReadAsync(connection, transaction, ct).ConfigureAwait(false);
        var next = await NextIdAsync(connection, transaction, ct).ConfigureAwait(false);
        var merged = EpgFeedMerger.Merge(existing, incoming, next);
        var remap = merged.Feeds.ToDictionary(feed => feed.Id, feed => feed.Id);
        await using (var links = connection.CreateCommand())
        {
            links.Transaction = transaction;
            links.CommandText = "SELECT epg_source_id FROM epg_programmes WHERE epg_source_id < 0 GROUP BY epg_source_id;";
            await using var reader = await links.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var old = reader.GetInt64(0);
                if (merged.IdMap.TryGetValue(old, out var mapped))
                {
                    remap[old] = mapped;
                }
            }
        }
        await ReplaceAsync(connection, transaction, merged.Feeds, ct).ConfigureAwait(false);
        foreach (var (old, mapped) in remap)
        {
            if (old == mapped) continue;
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE epg_programmes SET epg_source_id = $new WHERE epg_source_id = $old;";
            update.Parameters.AddWithValue("$new", mapped);
            update.Parameters.AddWithValue("$old", old);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return merged.IdMap;
    }

    internal async Task ReplaceAsync(IReadOnlyList<EpgFeed> feeds, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ReplaceAsync(connection, transaction, feeds, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task ReplaceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<EpgFeed> feeds,
        CancellationToken ct)
    {
        await using var delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM epg_feeds;";
        await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO epg_feeds (id, name, url, user_agent, source_id, last_sync_ms, last_error, sort_order)
            VALUES ($id, $name, $url, $ua, $src, $at, $err, $order);
            """;
        var id = insert.Parameters.Add("$id", SqliteType.Integer);
        var name = insert.Parameters.Add("$name", SqliteType.Text);
        var url = insert.Parameters.Add("$url", SqliteType.Text);
        var ua = insert.Parameters.Add("$ua", SqliteType.Text);
        var src = insert.Parameters.Add("$src", SqliteType.Integer);
        var at = insert.Parameters.Add("$at", SqliteType.Integer);
        var err = insert.Parameters.Add("$err", SqliteType.Text);
        var order = insert.Parameters.Add("$order", SqliteType.Integer);
        for (var i = 0; i < feeds.Count; i++)
        {
            var feed = feeds[i];
            id.Value = feed.Id;
            name.Value = feed.Name;
            url.Value = feed.Url;
            ua.Value = (object?)feed.UserAgent ?? DBNull.Value;
            src.Value = (object?)feed.SourceId ?? DBNull.Value;
            at.Value = (object?)feed.LastSyncAtMs ?? DBNull.Value;
            err.Value = (object?)feed.LastError ?? DBNull.Value;
            order.Value = i;
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task<IReadOnlyList<EpgFeed>> ReadAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT id, name, url, user_agent, last_sync_ms, last_error, source_id FROM epg_feeds ORDER BY sort_order, id;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<EpgFeed>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new EpgFeed(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetInt64(6)));
        }
        return result;
    }

    private static async Task<long> NextIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT MIN(id) FROM epg_feeds;";
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? -1 : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture) - 1;
    }

    private static async Task<int> NextOrderAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE(MAX(sort_order), -1) + 1 FROM epg_feeds;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task ExecuteAsync(
        string sql,
        Action<SqliteCommand> configure,
        CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        configure(command);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
