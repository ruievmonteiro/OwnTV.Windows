using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>CustomCategoryDao</c>. Flow-returning Room methods are exposed as snapshot reads here: WPF
/// has no Room <c>Flow</c>, so observing is a consumer concern and the SQL/projection stays identical.
/// The <c>PagingSource</c>-returning methods likewise return the full ordered list; paging is a caller
/// concern on Windows.
/// </summary>
public static class CustomCategoryDao
{
    private const string Columns = "`id`, `profileId`, `mediaType`, `contextKey`, `itemId`, `position`";

    // --- write side (mirrors ContentOrderDao) ---

    public static async Task<List<long>> InsertAllAsync(SqliteConnection connection, IReadOnlyList<CustomCategoryMemberEntity> rows, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var ids = new List<long>(rows.Count);
        foreach (var row in rows)
        {
            ArgumentNullException.ThrowIfNull(row);
            await using var command = connection
                .Command($"INSERT OR REPLACE INTO custom_category_members ({Columns}) VALUES ($id, $profileId, $mediaType, $contextKey, $itemId, $position)")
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
            .Command("DELETE FROM custom_category_members WHERE profileId = $profileId AND mediaType = $type AND contextKey = $contextKey")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$contextKey", contextKey);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Every custom-category membership of one profile: a restore's Replace, before the backup's are put back.</summary>
    public static async Task ClearProfileMembersAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM custom_category_members WHERE profileId = $profileId")
            .Bind("$profileId", profileId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Context keys that actually have membership rows for this profile/section.</summary>
    public static async Task<List<string>> ObserveContextKeysAsync(SqliteConnection connection, long profileId, MediaType type, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT DISTINCT contextKey FROM custom_category_members WHERE profileId = $profileId AND mediaType = $type")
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

    /// <summary>Replaces a context's entire membership in one transaction (commit point of a Move).</summary>
    public static Task ReplaceContextAsync(
        SqliteConnection connection,
        long profileId,
        MediaType type,
        string contextKey,
        IReadOnlyList<CustomCategoryMemberEntity> rows,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                await ClearContextAsync(conn, profileId, type, contextKey, token).ConfigureAwait(false);
                if (rows.Count > 0)
                {
                    await InsertAllAsync(conn, rows, token).ConfigureAwait(false);
                }
            },
            ct);
    }

    /// <summary>Highest existing position for a context — append-point for "Move to…".</summary>
    public static async Task<int> MaxPositionAsync(SqliteConnection connection, long profileId, MediaType type, string contextKey, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT COALESCE(MAX(position), -1) FROM custom_category_members WHERE profileId = $profileId AND mediaType = $type AND contextKey = $contextKey")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$contextKey", contextKey);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetInt32(0) : -1;
    }

    /// <summary>Appends one member atomically so two fast Move actions cannot receive the same position.</summary>
    public static Task AppendItemAsync(
        SqliteConnection connection,
        long profileId,
        MediaType type,
        string contextKey,
        long itemId,
        CancellationToken ct = default) =>
        MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                var position = await MaxPositionAsync(conn, profileId, type, contextKey, token).ConfigureAwait(false) + 1;
                var rows = new List<CustomCategoryMemberEntity>
                {
                    new()
                    {
                        ProfileId = profileId,
                        MediaType = type,
                        ContextKey = contextKey,
                        ItemId = itemId,
                        Position = position,
                    },
                };
                await InsertAllAsync(conn, rows, token).ConfigureAwait(false);
            },
            ct);

    /// <summary>Does this row already exist? The dry run before a sync counts what is genuinely new.</summary>
    public static async Task<bool> ExistsAsync(SqliteConnection connection, long profileId, MediaType type, string contextKey, long itemId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT EXISTS(SELECT 1 FROM custom_category_members WHERE profileId = $profileId AND mediaType = $type AND contextKey = $contextKey AND itemId = $itemId)")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$contextKey", contextKey)
            .Bind("$itemId", itemId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) && reader.GetInt64(0) != 0;
    }

    /// <summary>The custom categories <c>itemId</c> belongs to.</summary>
    public static async Task<List<string>> ContextsOfAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT DISTINCT contextKey FROM custom_category_members WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    /// <summary>Removes ONE membership row — "Move to…" away from a custom-category origin without keeping it.</summary>
    public static async Task DeleteItemAsync(SqliteConnection connection, long profileId, MediaType type, string contextKey, long itemId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM custom_category_members WHERE profileId = $profileId AND mediaType = $type AND contextKey = $contextKey AND itemId = $itemId")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$contextKey", contextKey)
            .Bind("$itemId", itemId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolvable member counts for the active sources — the "Move to…" dialog's per-row badges. A re-sync's
    /// stale ids and a disabled source are both invisible in the category, so neither may inflate the badge.
    /// </summary>
    public static async Task<List<CustomCategoryCount>> ObserveCountsByContextsAsync(
        SqliteConnection connection,
        long profileId,
        MediaType type,
        IReadOnlyList<string> contextKeys,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contextKeys);
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"""
            SELECT contextKey, COUNT(*) AS count FROM custom_category_members
            WHERE profileId = $profileId AND mediaType = $type AND contextKey IN ({MobileSql.InList("contextKeys", contextKeys.Count)}) AND (
            ($type = 'LIVE' AND itemId IN (SELECT id FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}))) OR
            ($type = 'MOVIE' AND itemId IN (SELECT id FROM movies WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}))) OR
            ($type = 'SERIES' AND itemId IN (SELECT id FROM series WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})))
            ) GROUP BY contextKey
            """;
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .BindList("contextKeys", contextKeys)
            .BindList("sourceIds", sourceIds);
        return await ReadCountsAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary><see cref="ObserveCountsByContextsAsync"/> without the items filed under <c>excluded</c> (locked categories).</summary>
    public static async Task<List<CustomCategoryCount>> ObserveCountsByContextsExcludingAsync(
        SqliteConnection connection,
        long profileId,
        MediaType type,
        IReadOnlyList<string> contextKeys,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<long> excluded,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contextKeys);
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(excluded);
        var sql =
            $"""
            SELECT contextKey, COUNT(*) AS count FROM custom_category_members
            WHERE profileId = $profileId AND mediaType = $type AND contextKey IN ({MobileSql.InList("contextKeys", contextKeys.Count)}) AND (
            ($type = 'LIVE' AND itemId IN (SELECT id FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})
            AND (categoryId IS NULL OR categoryId NOT IN ({MobileSql.InList("excluded", excluded.Count)})))) OR
            ($type = 'MOVIE' AND itemId IN (SELECT id FROM movies WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})
            AND (categoryId IS NULL OR categoryId NOT IN ({MobileSql.InList("excluded", excluded.Count)})))) OR
            ($type = 'SERIES' AND itemId IN (SELECT id FROM series WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})
            AND (categoryId IS NULL OR categoryId NOT IN ({MobileSql.InList("excluded", excluded.Count)}))))
            ) GROUP BY contextKey
            """;
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .BindList("contextKeys", contextKeys)
            .BindList("sourceIds", sourceIds)
            .BindList("excluded", excluded);
        return await ReadCountsAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Everything, for Backup &amp; Restore / re-sync snapshotting.</summary>
    public static async Task<List<CustomCategoryMemberEntity>> GetAllOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM custom_category_members");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<CustomCategoryMemberEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapCustomCategoryMember(reader));
        }

        return rows;
    }

    /// <summary>Stable customization keys for every live member of one custom category.</summary>
    public static async Task<List<string>> StableItemKeysAsync(SqliteConnection connection, long profileId, string contextKey, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                SELECT CAST(c.sourceId AS TEXT) || ':' || COALESCE(c.remoteId, c.name)
                FROM custom_category_members m INNER JOIN channels c ON m.mediaType = 'LIVE' AND m.itemId = c.id
                WHERE m.profileId = $profileId AND m.mediaType = 'LIVE' AND m.contextKey = $contextKey
                UNION ALL
                SELECT CAST(mv.sourceId AS TEXT) || ':' || COALESCE(mv.remoteId, mv.name)
                FROM custom_category_members m INNER JOIN movies mv ON m.mediaType = 'MOVIE' AND m.itemId = mv.id
                WHERE m.profileId = $profileId AND m.mediaType = 'MOVIE' AND m.contextKey = $contextKey
                UNION ALL
                SELECT CAST(s.sourceId AS TEXT) || ':' || COALESCE(s.remoteId, s.name)
                FROM custom_category_members m INNER JOIN series s ON m.mediaType = 'SERIES' AND m.itemId = s.id
                WHERE m.profileId = $profileId AND m.mediaType = 'SERIES' AND m.contextKey = $contextKey
                """)
            .Bind("$profileId", profileId)
            .Bind("$contextKey", contextKey);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    /// <summary>Membership rows tied to one source, joined to stable content keys (mirrors ContentOrderDao).</summary>
    public static async Task<List<CustomCategoryMemberExportRow>> ExportRowsForSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                SELECT m.profileId AS profileId, m.mediaType AS mediaType, m.itemId AS itemId,
                    m.contextKey AS contextKey, m.position AS position,
                    COALESCE(c.sourceId, mv.sourceId, s.sourceId) AS sourceId,
                    COALESCE(c.remoteId, mv.remoteId, s.remoteId) AS remoteId,
                    COALESCE(c.name, mv.name, s.name) AS name
                FROM custom_category_members m
                LEFT JOIN channels c ON m.mediaType = 'LIVE' AND m.itemId = c.id
                LEFT JOIN movies mv ON m.mediaType = 'MOVIE' AND m.itemId = mv.id
                LEFT JOIN series s ON m.mediaType = 'SERIES' AND m.itemId = s.id
                WHERE c.sourceId = $sourceId OR mv.sourceId = $sourceId OR s.sourceId = $sourceId
                """)
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<CustomCategoryMemberExportRow>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new CustomCategoryMemberExportRow(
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
            DELETE FROM custom_category_members WHERE profileId = $profileId AND mediaType = $type AND itemId IN ({MobileSql.InList("itemIds", itemIds.Count)}) AND (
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

    /// <summary>Drops membership rows whose content row no longer exists (mirrors FavoriteDao.purgeOrphans).</summary>
    public static async Task PurgeOrphansAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command(
            """
            DELETE FROM custom_category_members WHERE
            (mediaType = 'LIVE'   AND itemId NOT IN (SELECT id FROM channels)) OR
            (mediaType = 'MOVIE'  AND itemId NOT IN (SELECT id FROM movies))   OR
            (mediaType = 'SERIES' AND itemId NOT IN (SELECT id FROM series))
            """);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // --- browse side: paging / count / search (mirrors the ChannelDao manual-order joins) ---

    /// <summary>
    /// Paged content of a custom category in rail order. Membership defines the SET (INNER JOIN); the
    /// user's manual reorder rides content_order with the same contextKey, and items without an order row
    /// fall back to membership position (insertion order), or A–Z when <c>alpha</c>.
    /// </summary>
    public static Task<List<ChannelEntity>> PagingChannelsAsync(SqliteConnection connection, long profileId, string contextKey, IReadOnlyList<long> sourceIds, bool alpha, CancellationToken ct = default) =>
        QueryChannelsAsync(connection, profileId, contextKey, sourceIds, alpha, null, ct);

    public static Task<List<MovieEntity>> PagingMoviesAsync(SqliteConnection connection, long profileId, string contextKey, IReadOnlyList<long> sourceIds, bool alpha, CancellationToken ct = default) =>
        QueryMoviesAsync(connection, profileId, contextKey, sourceIds, alpha, null, ct);

    public static Task<List<SeriesEntity>> PagingSeriesAsync(SqliteConnection connection, long profileId, string contextKey, IReadOnlyList<long> sourceIds, bool alpha, CancellationToken ct = default) =>
        QuerySeriesAsync(connection, profileId, contextKey, sourceIds, alpha, null, ct);

    /// <summary>Live count of a custom category's in-scope items — the rail count badge.</summary>
    public static async Task<int> CountMembersAsync(SqliteConnection connection, long profileId, MediaType type, string contextKey, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"""
            SELECT COUNT(*) FROM custom_category_members m
            LEFT JOIN channels c ON m.mediaType = 'LIVE' AND m.itemId = c.id
            LEFT JOIN movies mv ON m.mediaType = 'MOVIE' AND m.itemId = mv.id
            LEFT JOIN series s ON m.mediaType = 'SERIES' AND m.itemId = s.id
            WHERE m.profileId = $profileId AND m.mediaType = $type AND m.contextKey = $contextKey
            AND COALESCE(c.sourceId, mv.sourceId, s.sourceId) IN ({MobileSql.InList("sourceIds", sourceIds.Count)})
            """;
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$contextKey", contextKey)
            .BindList("sourceIds", sourceIds);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary><see cref="CountMembersAsync"/> without the items filed under <c>excluded</c> (locked categories).</summary>
    public static async Task<int> CountMembersExcludingAsync(
        SqliteConnection connection,
        long profileId,
        MediaType type,
        string contextKey,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<long> excluded,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(excluded);
        var sql =
            $"""
            SELECT COUNT(*) FROM custom_category_members m
            LEFT JOIN channels c ON m.mediaType = 'LIVE' AND m.itemId = c.id
            LEFT JOIN movies mv ON m.mediaType = 'MOVIE' AND m.itemId = mv.id
            LEFT JOIN series s ON m.mediaType = 'SERIES' AND m.itemId = s.id
            WHERE m.profileId = $profileId AND m.mediaType = $type AND m.contextKey = $contextKey
            AND COALESCE(c.sourceId, mv.sourceId, s.sourceId) IN ({MobileSql.InList("sourceIds", sourceIds.Count)})
            AND (COALESCE(c.categoryId, mv.categoryId, s.categoryId) IS NULL
            OR COALESCE(c.categoryId, mv.categoryId, s.categoryId) NOT IN ({MobileSql.InList("excluded", excluded.Count)}))
            """;
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$contextKey", contextKey)
            .BindList("sourceIds", sourceIds)
            .BindList("excluded", excluded);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Content ids in one custom category — lets the Guide apply a custom-category filter.</summary>
    public static async Task<List<long>> ItemIdsAsync(SqliteConnection connection, long profileId, MediaType type, string contextKey, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT itemId FROM custom_category_members WHERE profileId = $profileId AND mediaType = $type AND contextKey = $contextKey")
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

    /// <summary>Bounded snapshot of a custom category in rail order — the Move session's in-memory reorder.</summary>
    public static Task<List<ChannelEntity>> SnapshotChannelsAsync(SqliteConnection connection, long profileId, string contextKey, IReadOnlyList<long> sourceIds, bool alpha, int limit, CancellationToken ct = default) =>
        QueryChannelsAsync(connection, profileId, contextKey, sourceIds, alpha, limit, ct);

    public static Task<List<MovieEntity>> SnapshotMoviesAsync(SqliteConnection connection, long profileId, string contextKey, IReadOnlyList<long> sourceIds, bool alpha, int limit, CancellationToken ct = default) =>
        QueryMoviesAsync(connection, profileId, contextKey, sourceIds, alpha, limit, ct);

    public static Task<List<SeriesEntity>> SnapshotSeriesAsync(SqliteConnection connection, long profileId, string contextKey, IReadOnlyList<long> sourceIds, bool alpha, int limit, CancellationToken ct = default) =>
        QuerySeriesAsync(connection, profileId, contextKey, sourceIds, alpha, limit, ct);

    /// <summary>In-category search (mirrors ChannelDao.searchInCategory), for custom categories.</summary>
    public static async Task<List<ChannelEntity>> SearchChannelsAsync(SqliteConnection connection, string key, long profileId, string contextKey, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"""
            SELECT c.* FROM channels c
            INNER JOIN custom_category_members m ON m.itemId = c.id AND m.profileId = $profileId AND m.mediaType = 'LIVE' AND m.contextKey = $contextKey
            WHERE c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND c.nameKey LIKE '%' || $key || '%'
            ORDER BY m.position, c.sortOrder, c.name
            """;
        await using var command = connection
            .Command(sql)
            .Bind("$key", key)
            .Bind("$profileId", profileId)
            .Bind("$contextKey", contextKey)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ChannelEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapChannel(reader));
        }

        return rows;
    }

    public static async Task<List<MovieEntity>> SearchMoviesAsync(SqliteConnection connection, string key, long profileId, string contextKey, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"""
            SELECT mv.* FROM movies mv
            INNER JOIN custom_category_members m ON m.itemId = mv.id AND m.profileId = $profileId AND m.mediaType = 'MOVIE' AND m.contextKey = $contextKey
            WHERE mv.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND mv.nameKey LIKE '%' || $key || '%'
            ORDER BY m.position, mv.sortOrder, mv.name
            """;
        await using var command = connection
            .Command(sql)
            .Bind("$key", key)
            .Bind("$profileId", profileId)
            .Bind("$contextKey", contextKey)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<MovieEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapMovie(reader));
        }

        return rows;
    }

    public static async Task<List<SeriesEntity>> SearchSeriesAsync(SqliteConnection connection, string key, long profileId, string contextKey, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"""
            SELECT s.* FROM series s
            INNER JOIN custom_category_members m ON m.itemId = s.id AND m.profileId = $profileId AND m.mediaType = 'SERIES' AND m.contextKey = $contextKey
            WHERE s.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND s.nameKey LIKE '%' || $key || '%'
            ORDER BY m.position, s.sortOrder, s.name
            """;
        await using var command = connection
            .Command(sql)
            .Bind("$key", key)
            .Bind("$profileId", profileId)
            .Bind("$contextKey", contextKey)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SeriesEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapSeries(reader));
        }

        return rows;
    }

    /// <summary>Shared body of the paging and snapshot channel queries; <c>limit</c> null means no LIMIT.</summary>
    private static async Task<List<ChannelEntity>> QueryChannelsAsync(
        SqliteConnection connection,
        long profileId,
        string contextKey,
        IReadOnlyList<long> sourceIds,
        bool alpha,
        int? limit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"""
            WITH base AS (SELECT c.id AS id, c.sortOrder AS so, c.name AS nm, c.nameKey AS nk, m.position AS mp, o.position AS pos
            FROM channels c INNER JOIN custom_category_members m ON m.itemId = c.id AND m.profileId = $profileId AND m.mediaType = 'LIVE' AND m.contextKey = $contextKey
            LEFT JOIN content_order o ON o.itemId = c.id AND o.profileId = $profileId AND o.mediaType = 'LIVE' AND o.contextKey = $contextKey
            WHERE c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})),
            slots AS (SELECT id, pos - (ROW_NUMBER() OVER (ORDER BY pos, id) - 1) AS slot, 0 AS grp, pos AS tie FROM base WHERE pos IS NOT NULL
            UNION ALL SELECT id, ROW_NUMBER() OVER (ORDER BY CASE WHEN $alpha THEN nk END, mp, so, nm) - 1 AS slot, 1 AS grp, 0 AS tie FROM base WHERE pos IS NULL)
            SELECT c.* FROM channels c INNER JOIN slots sl ON sl.id = c.id ORDER BY sl.slot, sl.grp, sl.tie
            """;
        if (limit is not null)
        {
            sql += "\nLIMIT $limit";
        }

        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .Bind("$contextKey", contextKey)
            .Bind("$alpha", alpha)
            .BindList("sourceIds", sourceIds);
        if (limit is not null)
        {
            command.Bind("$limit", limit.Value);
        }

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ChannelEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapChannel(reader));
        }

        return rows;
    }

    /// <summary>Shared body of the paging and snapshot movie queries; <c>limit</c> null means no LIMIT.</summary>
    private static async Task<List<MovieEntity>> QueryMoviesAsync(
        SqliteConnection connection,
        long profileId,
        string contextKey,
        IReadOnlyList<long> sourceIds,
        bool alpha,
        int? limit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"""
            WITH base AS (SELECT mv.id AS id, mv.sortOrder AS so, mv.name AS nm, mv.nameKey AS nk, m.position AS mp, o.position AS pos
            FROM movies mv INNER JOIN custom_category_members m ON m.itemId = mv.id AND m.profileId = $profileId AND m.mediaType = 'MOVIE' AND m.contextKey = $contextKey
            LEFT JOIN content_order o ON o.itemId = mv.id AND o.profileId = $profileId AND o.mediaType = 'MOVIE' AND o.contextKey = $contextKey
            WHERE mv.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})),
            slots AS (SELECT id, pos - (ROW_NUMBER() OVER (ORDER BY pos, id) - 1) AS slot, 0 AS grp, pos AS tie FROM base WHERE pos IS NOT NULL
            UNION ALL SELECT id, ROW_NUMBER() OVER (ORDER BY CASE WHEN $alpha THEN nk END, mp, so, nm) - 1 AS slot, 1 AS grp, 0 AS tie FROM base WHERE pos IS NULL)
            SELECT mv.* FROM movies mv INNER JOIN slots sl ON sl.id = mv.id ORDER BY sl.slot, sl.grp, sl.tie
            """;
        if (limit is not null)
        {
            sql += "\nLIMIT $limit";
        }

        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .Bind("$contextKey", contextKey)
            .Bind("$alpha", alpha)
            .BindList("sourceIds", sourceIds);
        if (limit is not null)
        {
            command.Bind("$limit", limit.Value);
        }

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<MovieEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapMovie(reader));
        }

        return rows;
    }

    /// <summary>Shared body of the paging and snapshot series queries; <c>limit</c> null means no LIMIT.</summary>
    private static async Task<List<SeriesEntity>> QuerySeriesAsync(
        SqliteConnection connection,
        long profileId,
        string contextKey,
        IReadOnlyList<long> sourceIds,
        bool alpha,
        int? limit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"""
            WITH base AS (SELECT s.id AS id, s.sortOrder AS so, s.name AS nm, s.nameKey AS nk, m.position AS mp, o.position AS pos
            FROM series s INNER JOIN custom_category_members m ON m.itemId = s.id AND m.profileId = $profileId AND m.mediaType = 'SERIES' AND m.contextKey = $contextKey
            LEFT JOIN content_order o ON o.itemId = s.id AND o.profileId = $profileId AND o.mediaType = 'SERIES' AND o.contextKey = $contextKey
            WHERE s.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})),
            slots AS (SELECT id, pos - (ROW_NUMBER() OVER (ORDER BY pos, id) - 1) AS slot, 0 AS grp, pos AS tie FROM base WHERE pos IS NOT NULL
            UNION ALL SELECT id, ROW_NUMBER() OVER (ORDER BY CASE WHEN $alpha THEN nk END, mp, so, nm) - 1 AS slot, 1 AS grp, 0 AS tie FROM base WHERE pos IS NULL)
            SELECT s.* FROM series s INNER JOIN slots sl ON sl.id = s.id ORDER BY sl.slot, sl.grp, sl.tie
            """;
        if (limit is not null)
        {
            sql += "\nLIMIT $limit";
        }

        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .Bind("$contextKey", contextKey)
            .Bind("$alpha", alpha)
            .BindList("sourceIds", sourceIds);
        if (limit is not null)
        {
            command.Bind("$limit", limit.Value);
        }

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SeriesEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapSeries(reader));
        }

        return rows;
    }

    private static async Task<List<CustomCategoryCount>> ReadCountsAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<CustomCategoryCount>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new CustomCategoryCount(reader.GetString(0), (int)reader.GetInt64(1)));
        }

        return rows;
    }

    private static async Task<int> ReadCountAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }
}

/// <summary>One custom category's member count, for the Move to… dialog badges.</summary>
public sealed record CustomCategoryCount(string ContextKey, int Count);

/// <summary>
/// One membership row joined to its content row's stable identity (Mobile's
/// <c>CustomCategoryMemberExportRow</c>); mirrors <see cref="ContentOrderExportRow"/>.
/// </summary>
public sealed record CustomCategoryMemberExportRow(
    long ProfileId,
    MediaType MediaType,
    long ItemId,
    string ContextKey,
    int Position,
    long SourceId,
    string? RemoteId,
    string? Name);
