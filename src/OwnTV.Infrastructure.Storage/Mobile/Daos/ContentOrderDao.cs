using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>ContentOrderDao</c>. Flow-returning Room methods are exposed as snapshot reads here: WPF
/// has no Room <c>Flow</c>, so observing is a consumer concern and the SQL/projection stays identical.
/// </summary>
public static class ContentOrderDao
{
    private const string Columns = "`id`, `profileId`, `mediaType`, `contextKey`, `itemId`, `position`";

    public static async Task<List<long>> InsertAllAsync(SqliteConnection connection, IReadOnlyList<ContentOrderEntity> rows, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var ids = new List<long>(rows.Count);
        foreach (var row in rows)
        {
            ArgumentNullException.ThrowIfNull(row);
            await using var command = connection
                .Command($"INSERT OR REPLACE INTO content_order ({Columns}) VALUES ($id, $profileId, $mediaType, $contextKey, $itemId, $position)")
                .Bind("$id", row.Id == 0 ? null : row.Id)
                .Bind("$profileId", row.ProfileId)
                .Bind("$mediaType", MobileConverters.ToDb(row.MediaType))
                .Bind("$contextKey", row.ContextKey)
                .Bind("$itemId", row.ItemId)
                .Bind("$position", row.Position);
            ids.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return ids;
    }

    public static async Task ClearContextAsync(SqliteConnection connection, long profileId, MediaType type, string contextKey, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM content_order WHERE profileId = $profileId AND mediaType = $type AND contextKey = $contextKey")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$contextKey", contextKey);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Every manual position of one profile: a restore's Replace, before the backup's are put back.</summary>
    public static async Task ClearProfileAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM content_order WHERE profileId = $profileId")
            .Bind("$profileId", profileId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Context keys that actually have manual-order rows for this profile/section.</summary>
    public static async Task<List<string>> ObserveContextKeysAsync(SqliteConnection connection, long profileId, MediaType type, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT DISTINCT contextKey FROM content_order WHERE profileId = $profileId AND mediaType = $type")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    /// <summary>Replaces a context's entire order in one transaction (commit point of a Move).</summary>
    public static Task ReplaceContextAsync(
        SqliteConnection connection,
        long profileId,
        MediaType type,
        string contextKey,
        IReadOnlyList<ContentOrderEntity> rows,
        CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) => await ReplaceContextCoreAsync(conn, profileId, type, contextKey, rows, token).ConfigureAwait(false),
            ct);

    /// <summary>
    /// Saves a Move of one list: <c>order</c> is the list as the move left it, <c>carried</c> the items the
    /// user moved. Only those and the items moved before keep a position — the rest go on following the
    /// sort chip around them. Favorites has no sort chip, so its whole order is kept.
    /// </summary>
    public static Task SaveMoveAsync(
        SqliteConnection connection,
        long profileId,
        MediaType type,
        string contextKey,
        IReadOnlyList<long> order,
        IReadOnlyCollection<long> carried,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(carried);
        return MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                var positions = new Dictionary<long, int>();
                if (contextKey == ContentOrderEntity.FavoriteContext)
                {
                    for (var i = 0; i < order.Count; i++)
                    {
                        positions[order[i]] = i;
                    }
                }
                else
                {
                    var moved = await MovedItemIdsAsync(conn, profileId, type, contextKey, token).ConfigureAwait(false);
                    var pinnedBefore = new HashSet<long>(moved);
                    var carriedSet = new HashSet<long>(carried);
                    for (var i = 0; i < order.Count; i++)
                    {
                        var id = order[i];
                        if (pinnedBefore.Contains(id) || carriedSet.Contains(id))
                        {
                            positions[id] = i;
                        }
                    }
                }

                var rows = positions
                    .Select(pair => new ContentOrderEntity
                    {
                        ProfileId = profileId,
                        MediaType = type,
                        ContextKey = contextKey,
                        ItemId = pair.Key,
                        Position = pair.Value,
                    })
                    .ToList();
                await ReplaceContextCoreAsync(conn, profileId, type, contextKey, rows, token).ConfigureAwait(false);
            },
            ct);
    }

    /// <summary>
    /// Drops every list order except <c>keep</c> (Favorites). Run once: orders saved by older versions
    /// held every item of the list, so nothing in it could follow the sort chip.
    /// </summary>
    public static async Task DropListOrdersExceptAsync(SqliteConnection connection, string keep, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM content_order WHERE contextKey != $keep")
            .Bind("$keep", keep);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Does this row already exist? The dry run before a sync counts what is genuinely new.</summary>
    public static async Task<bool> ExistsAsync(SqliteConnection connection, long profileId, MediaType type, string contextKey, long itemId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT EXISTS(SELECT 1 FROM content_order WHERE profileId = $profileId AND mediaType = $type AND contextKey = $contextKey AND itemId = $itemId)")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$contextKey", contextKey)
            .Bind("$itemId", itemId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) && reader.GetInt64(0) != 0;
    }

    /// <summary>The items of one list that the user moved by hand (they keep a saved position).</summary>
    public static async Task<List<long>> MovedItemIdsAsync(SqliteConnection connection, long profileId, MediaType type, string contextKey, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT itemId FROM content_order WHERE profileId = $profileId AND mediaType = $type AND contextKey = $contextKey")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$contextKey", contextKey);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<long>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetInt64(0));
        }

        return rows;
    }

    /// <summary>Everything, for Backup &amp; Restore / re-sync snapshotting.</summary>
    public static async Task<List<ContentOrderEntity>> GetAllOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM content_order");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ContentOrderEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapContentOrder(reader));
        }

        return rows;
    }

    /// <summary>Manual-order rows tied to one source, joined to stable content keys (LIVE/MOVIE/SERIES only).</summary>
    public static async Task<List<ContentOrderExportRow>> ExportRowsForSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                SELECT o.profileId AS profileId, o.mediaType AS mediaType, o.itemId AS itemId,
                    o.contextKey AS contextKey, o.position AS position,
                    COALESCE(c.sourceId, m.sourceId, s.sourceId) AS sourceId,
                    COALESCE(c.remoteId, m.remoteId, s.remoteId) AS remoteId,
                    COALESCE(c.name, m.name, s.name) AS name
                FROM content_order o
                LEFT JOIN channels c ON o.mediaType = 'LIVE' AND o.itemId = c.id
                LEFT JOIN movies m ON o.mediaType = 'MOVIE' AND o.itemId = m.id
                LEFT JOIN series s ON o.mediaType = 'SERIES' AND o.itemId = s.id
                WHERE c.sourceId = $sourceId OR m.sourceId = $sourceId OR s.sourceId = $sourceId
                """)
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ContentOrderExportRow>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new ContentOrderExportRow(
                reader.GetInt64(0),
                MobileConverters.MediaTypeFromDb(reader.GetString(1)),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.GetInt32(4),
                reader.GetInt64(5),
                reader.GetNullableString(6),
                reader.GetNullableString(7)));
        }

        return rows;
    }

    /// <summary>Snapshot-scoped orphan drop (as FavoriteDao.purgeSnapshotOrphan) for many ids at once.</summary>
    public static async Task PurgeSnapshotOrphansAsync(SqliteConnection connection, long profileId, MediaType type, IReadOnlyList<long> itemIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var sql =
            $"""
            DELETE FROM content_order WHERE profileId = $profileId AND mediaType = $type AND itemId IN ({MobileSql.InList("itemIds", itemIds.Count)}) AND (
            ($type = 'LIVE'   AND itemId NOT IN (SELECT id FROM channels)) OR
            ($type = 'MOVIE'  AND itemId NOT IN (SELECT id FROM movies))   OR
            ($type = 'SERIES' AND itemId NOT IN (SELECT id FROM series))
            )
            """;
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .BindList("itemIds", itemIds);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops order rows whose content row no longer exists — content is clear-then-insert on every sync,
    /// so an item's itemId goes stale. Episodes never appear here (items only — LIVE/MOVIE/SERIES).
    /// </summary>
    public static async Task PurgeOrphansAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command(
            """
            DELETE FROM content_order WHERE
            (mediaType = 'LIVE'   AND itemId NOT IN (SELECT id FROM channels)) OR
            (mediaType = 'MOVIE'  AND itemId NOT IN (SELECT id FROM movies))   OR
            (mediaType = 'SERIES' AND itemId NOT IN (SELECT id FROM series))
            """);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Body of <see cref="ReplaceContextAsync"/> and <see cref="SaveMoveAsync"/>. Both Room methods are
    /// <c>@Transaction</c>, so the statements must run inside the caller's single transaction rather than
    /// starting a nested one.
    /// </summary>
    private static async Task ReplaceContextCoreAsync(
        SqliteConnection connection,
        long profileId,
        MediaType type,
        string contextKey,
        IReadOnlyList<ContentOrderEntity> rows,
        CancellationToken ct)
    {
        await ClearContextAsync(connection, profileId, type, contextKey, ct).ConfigureAwait(false);
        if (rows.Count > 0)
        {
            await InsertAllAsync(connection, rows, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// One manual-order row joined to its content row's stable identity (Mobile's
/// <c>ContentOrderExportRow</c>): order rows carry a context key + position instead of a timestamp and
/// never cover episodes.
/// </summary>
public sealed record ContentOrderExportRow(
    long ProfileId,
    MediaType MediaType,
    long ItemId,
    string ContextKey,
    int Position,
    long SourceId,
    string? RemoteId,
    string? Name);
