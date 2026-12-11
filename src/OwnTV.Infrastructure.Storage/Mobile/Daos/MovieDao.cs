using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>One category's current item count for a source (re-sync delta check).</summary>
public sealed record CategoryItemCount(long CategoryId, int ItemCount);

/// <summary>Bounded provider row returned by the indexed exact or FTS Trending lookups.</summary>
public sealed record TrendingCatalogRow(
    long Id,
    long SourceId,
    long? CategoryId,
    string Name,
    int? Year,
    string? RemoteId,
    int SortOrder,
    string CanonicalTitle,
    string TitleSignature,
    int? ParsedYear,
    string? ProviderLanguage,
    int QualityRank,
    string? AdvertisedCapabilities);

/// <summary>
/// Mobile <c>MovieDao</c>. Room <c>Flow</c> and <c>PagingSource</c> methods are snapshot reads on
/// Windows: this layer has no Room observer, so observing is a consumer concern and the SQL, filters
/// and ordering stay the ones Room executes.
/// </summary>
public static class MovieDao
{
    /// <summary>Room's <c>PARKED_SORT_ORDER</c>: where a range parks its rows until the batch ends.</summary>
    private const int ParkedSortOrder = 1_000_000_000;

    // Column list in the exact order of the room-57 CREATE TABLE statement.
    private const string InsertColumns =
        "`id`, `sourceId`, `categoryId`, `name`, `posterUrl`, `backdropUrl`, `year`, `rating`, " +
        "`durationSecs`, `plot`, `streamUrl`, `containerExt`, `remoteId`, `addedAt`, `sortOrder`, " +
        "`httpHeaders`, `drmConfig`, `manifestType`, `contentHash`, `canonicalTitle`, " +
        "`titleSignature`, `parsedYear`, `providerLanguage`, `qualityRank`, " +
        "`advertisedCapabilities`, `nameKey`";

    private const string InsertValues =
        "$id, $sourceId, $categoryId, $name, $posterUrl, $backdropUrl, $year, $rating, " +
        "$durationSecs, $plot, $streamUrl, $containerExt, $remoteId, $addedAt, $sortOrder, " +
        "$httpHeaders, $drmConfig, $manifestType, $contentHash, $canonicalTitle, " +
        "$titleSignature, $parsedYear, $providerLanguage, $qualityRank, " +
        "$advertisedCapabilities, $nameKey";

    // Every column except the auto-generated primary key.
    private const string UpdateColumns =
        "`sourceId` = $sourceId, `categoryId` = $categoryId, `name` = $name, " +
        "`posterUrl` = $posterUrl, `backdropUrl` = $backdropUrl, `year` = $year, `rating` = $rating, " +
        "`durationSecs` = $durationSecs, `plot` = $plot, `streamUrl` = $streamUrl, " +
        "`containerExt` = $containerExt, `remoteId` = $remoteId, `addedAt` = $addedAt, " +
        "`sortOrder` = $sortOrder, `httpHeaders` = $httpHeaders, `drmConfig` = $drmConfig, " +
        "`manifestType` = $manifestType, `contentHash` = $contentHash, " +
        "`canonicalTitle` = $canonicalTitle, `titleSignature` = $titleSignature, " +
        "`parsedYear` = $parsedYear, `providerLanguage` = $providerLanguage, " +
        "`qualityRank` = $qualityRank, `advertisedCapabilities` = $advertisedCapabilities, " +
        "`nameKey` = $nameKey";

    private const string UpsertSql =
        $"INSERT OR REPLACE INTO movies ({InsertColumns}) VALUES ({InsertValues})";

    private const string InsertIgnoreSql =
        $"INSERT OR IGNORE INTO movies ({InsertColumns}) VALUES ({InsertValues})";

    private const string UpdateSql = $"UPDATE movies SET {UpdateColumns} WHERE id = $id";

    /// <summary>Manual-order snapshot; identical to the paging query apart from the caller's limit.</summary>
    private const string ManualCategorySql = """
        WITH base AS (SELECT m.id AS id, m.sortOrder AS so, m.name AS nm, m.nameKey AS nk, 0 AS mp, o.position AS pos
            FROM movies m
            LEFT JOIN content_order o ON o.itemId = m.id AND o.profileId = $profileId AND o.mediaType = 'MOVIE' AND o.contextKey = $contextKey
            WHERE m.categoryId = $categoryId),
        slots AS (SELECT id, pos - (ROW_NUMBER() OVER (ORDER BY pos, id) - 1) AS slot, 0 AS grp, pos AS tie FROM base WHERE pos IS NOT NULL
            UNION ALL SELECT id, ROW_NUMBER() OVER (ORDER BY CASE WHEN $alpha THEN nk END, mp, so, nm) - 1 AS slot, 1 AS grp, 0 AS tie FROM base WHERE pos IS NULL)
        SELECT m.* FROM movies m INNER JOIN slots sl ON sl.id = m.id ORDER BY sl.slot, sl.grp, sl.tie
        """;

    private static string ManualFavoritesSql(int sourceCount) => $"""
        SELECT m.* FROM movies m
            INNER JOIN favorites f ON f.itemId = m.id AND f.mediaType = 'MOVIE'
            LEFT JOIN content_order o ON o.itemId = m.id AND o.profileId = $profileId AND o.mediaType = 'MOVIE' AND o.contextKey = $contextKey
            WHERE f.profileId = $profileId AND m.sourceId IN ({MobileSql.InList("sourceIds", sourceCount)})
            ORDER BY (CASE WHEN o.position IS NULL THEN 1 ELSE 0 END), o.position, f.addedAt DESC
        """;

    // --- Writes ---

    public static async Task<List<long>> UpsertAllNormalizedAsync(
        SqliteConnection connection,
        IReadOnlyList<MovieEntity> movies,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(movies);

        var rowIds = new List<long>(movies.Count);
        foreach (var movie in movies)
        {
            await using var command = BindMovie(connection.Command(UpsertSql), movie);
            rowIds.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return rowIds;
    }

    /// <summary>
    /// Mobile <c>upsertAll</c> re-derives the provider-catalogue metadata before the write
    /// (<c>withProviderCatalogMetadata</c>). That parser belongs to the catalog layer, not to this
    /// persistence port, so callers must hand over entities that already carry it.
    /// </summary>
    public static Task<List<long>> UpsertAllAsync(
        SqliteConnection connection,
        IReadOnlyList<MovieEntity> movies,
        CancellationToken ct = default) =>
        UpsertAllNormalizedAsync(connection, movies, ct);

    public static async Task<List<long>> InsertAllNormalizedAsync(
        SqliteConnection connection,
        IReadOnlyList<MovieEntity> movies,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(movies);

        var rowIds = new List<long>(movies.Count);
        foreach (var movie in movies)
        {
            await using var command = BindMovie(connection.Command(InsertIgnoreSql), movie);
            rowIds.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return rowIds;
    }

    /// <summary>See <see cref="UpsertAllAsync"/>: the metadata parser is a catalog-layer concern.</summary>
    public static Task<List<long>> InsertAllAsync(
        SqliteConnection connection,
        IReadOnlyList<MovieEntity> movies,
        CancellationToken ct = default) =>
        InsertAllNormalizedAsync(connection, movies, ct);

    public static async Task UpdateAllNormalizedAsync(
        SqliteConnection connection,
        IReadOnlyList<MovieEntity> movies,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(movies);

        foreach (var movie in movies)
        {
            await using var command = BindMovie(connection.Command(UpdateSql), movie);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>See <see cref="UpsertAllAsync"/>: the metadata parser is a catalog-layer concern.</summary>
    public static Task UpdateAllAsync(
        SqliteConnection connection,
        IReadOnlyList<MovieEntity> movies,
        CancellationToken ct = default) =>
        UpdateAllNormalizedAsync(connection, movies, ct);

    public static async Task ClearSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM movies WHERE sourceId = $sourceId")
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // --- Reads ---

    public static async Task<MovieEntity?> GetByIdAsync(SqliteConnection connection, long id, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM movies WHERE id = $id").Bind("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapMovie(reader) : null;
    }

    public static async Task<List<MovieEntity>> GetByIdsAsync(
        SqliteConnection connection,
        IReadOnlyList<long> ids,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT * FROM movies WHERE id IN ({MobileSql.InList("ids", ids.Count)})")
            .BindList("ids", ids);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    // --- Stable-key lookups (Backup & Restore resolution: content ids change on re-sync) ---

    public static async Task<MovieEntity?> FindByRemoteAsync(
        SqliteConnection connection,
        long sourceId,
        string remoteId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM movies WHERE sourceId = $sourceId AND remoteId = $remoteId LIMIT 1")
            .Bind("$sourceId", sourceId)
            .Bind("$remoteId", remoteId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapMovie(reader) : null;
    }

    public static async Task<List<MovieEntity>> FindByRemoteIdsAsync(
        SqliteConnection connection,
        long sourceId,
        IReadOnlyList<string> remoteIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT * FROM movies WHERE sourceId = $sourceId AND remoteId IN ({MobileSql.InList("remoteIds", remoteIds.Count)})")
            .Bind("$sourceId", sourceId)
            .BindList("remoteIds", remoteIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    public static async Task<List<string>> RemoteIdsForSourceAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT remoteId FROM movies WHERE sourceId = $sourceId AND remoteId IS NOT NULL")
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    public static async Task<List<ContentHashProjection>> ContentHashesForSourceAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT remoteId, id, contentHash, sortOrder FROM movies WHERE sourceId = $sourceId AND remoteId IS NOT NULL")
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ContentHashProjection>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new ContentHashProjection(
                Id: reader.GetInt64(1),
                RemoteId: reader.GetString(0),
                ContentHash: reader.GetInt32(2),
                SortOrder: reader.GetInt32(3)));
        }

        return rows;
    }

    /// <summary>
    /// Write only the position of a row whose content did not change. <c>@Update</c> writes every
    /// column and re-derives the provider-catalogue metadata for a row that merely slid down the list.
    /// </summary>
    public static async Task SetSortOrderAsync(
        SqliteConnection connection,
        long id,
        int sortOrder,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE movies SET sortOrder = $sortOrder WHERE id = $id")
            .Bind("$sortOrder", sortOrder)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>One transaction for the whole batch; without it each statement pays its own commit.</summary>
    public static Task ApplyPositionMovesAsync(
        SqliteConnection connection,
        IReadOnlyList<long> ids,
        IReadOnlyList<int> sortOrders,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(sortOrders);

        return MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                for (var i = 0; i < ids.Count; i++)
                {
                    await SetSortOrderAsync(conn, ids[i], sortOrders[i], token).ConfigureAwait(false);
                }
            },
            ct);
    }

    /// <summary>
    /// Shift every row of this source whose position lies in a span — one statement instead of one
    /// write per row. The caller has already proved the span holds only the rows it means to move.
    /// </summary>
    public static async Task ShiftSortOrdersAsync(
        SqliteConnection connection,
        long sourceId,
        int fromSortOrder,
        int toSortOrder,
        int delta,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE movies SET sortOrder = sortOrder + $delta WHERE sourceId = $sourceId AND sortOrder BETWEEN $fromSortOrder AND $toSortOrder")
            .Bind("$sourceId", sourceId)
            .Bind("$fromSortOrder", fromSortOrder)
            .Bind("$toSortOrder", toSortOrder)
            .Bind("$delta", delta);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Takes <c>PARKED_SORT_ORDER</c> off the rows <c>applyPositionRanges</c> parked.</summary>
    public static async Task UnparkSortOrdersAsync(
        SqliteConnection connection,
        long sourceId,
        int parked = ParkedSortOrder,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE movies SET sortOrder = sortOrder - $parked WHERE sourceId = $sourceId AND sortOrder >= $parked / 2")
            .Bind("$sourceId", sourceId)
            .Bind("$parked", parked);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Every range parks its rows, so no range shifts a row twice.</summary>
    public static Task ApplyPositionRangesAsync(
        SqliteConnection connection,
        long sourceId,
        IReadOnlyList<int> froms,
        IReadOnlyList<int> tos,
        IReadOnlyList<int> deltas,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(froms);
        ArgumentNullException.ThrowIfNull(tos);
        ArgumentNullException.ThrowIfNull(deltas);

        return MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                for (var i = 0; i < froms.Count; i++)
                {
                    await ShiftSortOrdersAsync(
                        conn,
                        sourceId,
                        froms[i],
                        tos[i],
                        deltas[i] + ParkedSortOrder,
                        token).ConfigureAwait(false);
                }

                await UnparkSortOrdersAsync(conn, sourceId, ParkedSortOrder, token).ConfigureAwait(false);
            },
            ct);
    }

    public static async Task DeleteByRemoteIdsAsync(
        SqliteConnection connection,
        long sourceId,
        IReadOnlyList<string> remoteIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"DELETE FROM movies WHERE sourceId = $sourceId AND remoteId IN ({MobileSql.InList("remoteIds", remoteIds.Count)})")
            .Bind("$sourceId", sourceId)
            .BindList("remoteIds", remoteIds);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>One-time cleanup of pre-stable-key M3U rows (remoteId was always NULL).</summary>
    public static async Task DeleteNullRemoteIdsAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM movies WHERE sourceId = $sourceId AND remoteId IS NULL")
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // --- Re-sync delta check (Stalker paged catalogs): skip unchanged categories ---

    public static async Task<List<CategoryItemCount>> CountsByCategoryOnceAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT categoryId, COUNT(*) AS itemCount FROM movies WHERE sourceId = $sourceId AND categoryId IS NOT NULL GROUP BY categoryId")
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadCategoryItemCountsAsync(reader, ct).ConfigureAwait(false);
    }

    public static async Task<List<string>> RemoteIdsForCategoryAsync(
        SqliteConnection connection,
        long sourceId,
        long categoryId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT remoteId FROM movies WHERE sourceId = $sourceId AND categoryId = $categoryId AND remoteId IS NOT NULL")
            .Bind("$sourceId", sourceId)
            .Bind("$categoryId", categoryId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    /// <summary>
    /// Prune scope for the per-category sync fallback: rows in the categories that were fetched
    /// successfully. Rows with no category are never returned by a per-category request.
    /// </summary>
    public static async Task<List<string>> RemoteIdsInCategoriesAsync(
        SqliteConnection connection,
        long sourceId,
        IReadOnlyList<long> categoryIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT remoteId FROM movies WHERE sourceId = $sourceId AND categoryId IN ({MobileSql.InList("categoryIds", categoryIds.Count)}) AND remoteId IS NOT NULL")
            .Bind("$sourceId", sourceId)
            .BindList("categoryIds", categoryIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    /// <summary>Exact name, read through the <c>(sourceId, nameKey)</c> index.</summary>
    public static Task<MovieEntity?> FindByNameAsync(
        SqliteConnection connection,
        long sourceId,
        string name,
        CancellationToken ct = default) =>
        FindByNameByKeyAsync(connection, sourceId, MobileText.NameKey(name), name, ct);

    public static async Task<MovieEntity?> FindByNameByKeyAsync(
        SqliteConnection connection,
        long sourceId,
        string key,
        string name,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM movies WHERE sourceId = $sourceId AND nameKey = $key AND name = $name LIMIT 1")
            .Bind("$sourceId", sourceId)
            .Bind("$key", key)
            .Bind("$name", name);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapMovie(reader) : null;
    }

    // --- Paging snapshots (`PagingSource` in Mobile) ---

    public static Task<List<MovieEntity>> PagingByCategoryAsync(
        SqliteConnection connection,
        long categoryId,
        CancellationToken ct = default) =>
        QueryMoviesAsync(
            connection,
            "SELECT * FROM movies WHERE categoryId = $categoryId ORDER BY sortOrder ASC, name ASC",
            ct,
            ("$categoryId", categoryId));

    public static Task<List<MovieEntity>> PagingByCategoryAlphaAsync(
        SqliteConnection connection,
        long categoryId,
        CancellationToken ct = default) =>
        QueryMoviesAsync(
            connection,
            "SELECT * FROM movies WHERE categoryId = $categoryId ORDER BY nameKey ASC, name ASC",
            ct,
            ("$categoryId", categoryId));

    public static Task<List<MovieEntity>> PagingAllAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        QueryMoviesInSourcesAsync(connection, "SELECT * FROM movies WHERE sourceId IN ({0}) ORDER BY nameKey ASC, name ASC", sourceIds, ct);

    public static Task<List<MovieEntity>> PagingAllOriginalAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        QueryMoviesInSourcesAsync(connection, "SELECT * FROM movies WHERE sourceId IN ({0}) ORDER BY sourceId ASC, sortOrder ASC, name ASC", sourceIds, ct);

    // Highest provider rating first; unrated (NULL) sink to the bottom (SQLite sorts NULL last in DESC).
    public static Task<List<MovieEntity>> PagingAllRatingAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        QueryMoviesInSourcesAsync(connection, "SELECT * FROM movies WHERE sourceId IN ({0}) ORDER BY rating DESC, name ASC", sourceIds, ct);

    public static Task<List<MovieEntity>> PagingByCategoryRatingAsync(
        SqliteConnection connection,
        long categoryId,
        CancellationToken ct = default) =>
        QueryMoviesAsync(
            connection,
            "SELECT * FROM movies WHERE categoryId = $categoryId ORDER BY rating DESC, name ASC",
            ct,
            ("$categoryId", categoryId));

    // Date added / last modification (newest first). NULLs sort lowest, then sortOrder DESC.
    public static Task<List<MovieEntity>> PagingAllDateAddedAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        QueryMoviesInSourcesAsync(connection, "SELECT * FROM movies WHERE sourceId IN ({0}) ORDER BY addedAt DESC, sortOrder DESC, id DESC", sourceIds, ct);

    public static Task<List<MovieEntity>> PagingByCategoryDateAddedAsync(
        SqliteConnection connection,
        long categoryId,
        CancellationToken ct = default) =>
        QueryMoviesAsync(
            connection,
            "SELECT * FROM movies WHERE categoryId = $categoryId ORDER BY addedAt DESC, sortOrder DESC, id DESC",
            ct,
            ("$categoryId", categoryId));

    public static async Task<List<MovieEntity>> SearchAllDateAddedAsync(
        SqliteConnection connection,
        string key,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT * FROM movies WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND nameKey LIKE '%' || $key || '%' ORDER BY addedAt DESC, sortOrder DESC, id DESC")
            .Bind("$key", key)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    public static async Task<List<MovieEntity>> SearchInCategoryDateAddedAsync(
        SqliteConnection connection,
        string key,
        long categoryId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM movies WHERE categoryId = $categoryId AND nameKey LIKE '%' || $key || '%' ORDER BY addedAt DESC, sortOrder DESC, id DESC")
            .Bind("$key", key)
            .Bind("$categoryId", categoryId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    // --- Manual order (Move) ---

    /// <summary>
    /// Moved rows keep their saved position; the rest follow <paramref name="alpha"/> (A–Z) or the
    /// playlist order around them — the same rule as <c>placePinned</c> for categories.
    /// </summary>
    public static Task<List<MovieEntity>> PagingByCategoryManualAsync(
        SqliteConnection connection,
        long categoryId,
        long profileId,
        string contextKey,
        bool alpha,
        CancellationToken ct = default) =>
        QueryManualCategoryAsync(connection, categoryId, profileId, contextKey, alpha, null, ct);

    public static Task<List<MovieEntity>> PagingFavoritesManualAsync(
        SqliteConnection connection,
        long profileId,
        string contextKey,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        QueryManualFavoritesAsync(connection, profileId, contextKey, sourceIds, null, ct);

    public static Task<List<MovieEntity>> SnapshotByCategoryManualAsync(
        SqliteConnection connection,
        long categoryId,
        long profileId,
        string contextKey,
        bool alpha,
        int limit,
        CancellationToken ct = default) =>
        QueryManualCategoryAsync(connection, categoryId, profileId, contextKey, alpha, limit, ct);

    public static Task<List<MovieEntity>> SnapshotFavoritesManualAsync(
        SqliteConnection connection,
        long profileId,
        string contextKey,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default) =>
        QueryManualFavoritesAsync(connection, profileId, contextKey, sourceIds, limit, ct);

    // --- Counts ---

    public static Task<int> CountByCategoryAsync(
        SqliteConnection connection,
        long categoryId,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection.Command("SELECT COUNT(*) FROM movies WHERE categoryId = $categoryId").Bind("$categoryId", categoryId),
            ct);

    /// <summary>Every category of <paramref name="sourceIds"/> at once — the counts beside each category.</summary>
    public static async Task<List<CategoryItemCount>> ObserveCountsByCategoryAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT categoryId, COUNT(*) AS itemCount FROM movies WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND categoryId IS NOT NULL GROUP BY categoryId")
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadCategoryItemCountsAsync(reader, ct).ConfigureAwait(false);
    }

    public static Task<int> CountAllAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection
                .Command($"SELECT COUNT(*) FROM movies WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})")
                .BindList("sourceIds", sourceIds),
            ct);

    /// <summary>"All Movies" count with hidden categories excluded (matches the filtered ALL list).</summary>
    public static Task<int> CountAllExcludingAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<long> excludedCategoryIds,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection
                .Command(
                    $"SELECT COUNT(*) FROM movies WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                    $"AND (categoryId IS NULL OR categoryId NOT IN ({MobileSql.InList("excludedCategoryIds", excludedCategoryIds.Count)}))")
                .BindList("sourceIds", sourceIds)
                .BindList("excludedCategoryIds", excludedCategoryIds),
            ct);

    public static Task<int> CountForSourceOnceAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection.Command("SELECT COUNT(*) FROM movies WHERE sourceId = $sourceId").Bind("$sourceId", sourceId),
            ct);

    // --- Trending ---

    public static Task<List<MovieEntity>> TrendingMetadataBackfillAsync(
        SqliteConnection connection,
        long sourceId,
        int limit,
        CancellationToken ct = default) =>
        QueryMoviesAsync(
            connection,
            "SELECT * FROM movies WHERE sourceId = $sourceId AND titleSignature = '' LIMIT $limit",
            ct,
            ("$sourceId", sourceId),
            ("$limit", limit));

    public static Task<int> TrendingMetadataBackfillCountAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection
                .Command("SELECT COUNT(*) FROM movies WHERE sourceId = $sourceId AND titleSignature = ''")
                .Bind("$sourceId", sourceId),
            ct);

    public static async Task<List<TrendingCatalogRow>> TrendingExactAsync(
        SqliteConnection connection,
        long sourceId,
        IReadOnlyList<string> titleSignatures,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT id, sourceId, categoryId, name, year, remoteId, sortOrder, canonicalTitle, " +
                $"titleSignature, parsedYear, providerLanguage, qualityRank, advertisedCapabilities FROM movies " +
                $"WHERE sourceId = $sourceId AND titleSignature IN ({MobileSql.InList("titleSignatures", titleSignatures.Count)}) " +
                "ORDER BY sortOrder ASC, name ASC, id ASC")
            .Bind("$sourceId", sourceId)
            .BindList("titleSignatures", titleSignatures);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadTrendingRowsAsync(reader, ct).ConfigureAwait(false);
    }

    public static async Task<List<TrendingCatalogRow>> TrendingFtsAsync(
        SqliteConnection connection,
        long sourceId,
        string ftsQuery,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT id, sourceId, categoryId, name, year, remoteId, sortOrder, canonicalTitle, " +
                "titleSignature, parsedYear, providerLanguage, qualityRank, advertisedCapabilities FROM movies " +
                "WHERE sourceId = $sourceId AND id IN " +
                "(SELECT rowid FROM movies_fts WHERE movies_fts MATCH $ftsQuery) " +
                "ORDER BY sortOrder ASC, name ASC, id ASC LIMIT $limit")
            .Bind("$sourceId", sourceId)
            .Bind("$ftsQuery", ftsQuery)
            .Bind("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadTrendingRowsAsync(reader, ct).ConfigureAwait(false);
    }

    // --- Search ---

    public static async Task<List<MovieEntity>> SearchAsync(
        SqliteConnection connection,
        string query,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                $"SELECT * FROM movies WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                "AND id IN (SELECT rowid FROM movies_fts WHERE movies_fts MATCH $query) ORDER BY nameKey ASC, name ASC")
            .Bind("$query", query)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    // --- Inline folder-scoped search (substring) ---

    public static Task<List<MovieEntity>> SearchAllAsync(
        SqliteConnection connection,
        string key,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        QueryMoviesInSourcesAsync(
            connection,
            "SELECT * FROM movies WHERE sourceId IN ({0}) AND nameKey LIKE '%' || $key || '%' ORDER BY nameKey ASC, name ASC",
            sourceIds,
            ct,
            ("$key", key));

    public static Task<List<MovieEntity>> SearchInCategoryAsync(
        SqliteConnection connection,
        string key,
        long categoryId,
        CancellationToken ct = default) =>
        QueryMoviesAsync(
            connection,
            "SELECT * FROM movies WHERE categoryId = $categoryId AND nameKey LIKE '%' || $key || '%' ORDER BY sortOrder ASC, name ASC",
            ct,
            ("$key", key),
            ("$categoryId", categoryId));

    /// <summary>Bounded list for global search (across all of a profile's sources).</summary>
    public static async Task<List<MovieEntity>> SearchListAsync(
        SqliteConnection connection,
        string key,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT * FROM movies WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND nameKey LIKE '%' || $key || '%' ORDER BY nameKey ASC, name ASC LIMIT $limit")
            .Bind("$key", key)
            .Bind("$limit", limit)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// FTS-backed bounded list for global as-you-type search: an index-served prefix-token match
    /// instead of the leading-wildcard LIKE above. <paramref name="ftsQuery"/> must already be a
    /// sanitized FTS MATCH expression.
    /// </summary>
    public static async Task<List<MovieEntity>> SearchListFtsAsync(
        SqliteConnection connection,
        string ftsQuery,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                $"SELECT * FROM movies WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                "AND id IN (SELECT rowid FROM movies_fts WHERE movies_fts MATCH $ftsQuery) ORDER BY nameKey ASC, name ASC LIMIT $limit")
            .Bind("$ftsQuery", ftsQuery)
            .Bind("$limit", limit)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    public static async Task<List<MovieEntity>> SearchFavoritesAsync(
        SqliteConnection connection,
        string key,
        long profileId,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT m.* FROM movies m INNER JOIN favorites f ON f.itemId = m.id AND f.mediaType = 'MOVIE' " +
                $"WHERE f.profileId = $profileId AND m.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                "AND m.nameKey LIKE '%' || $key || '%' ORDER BY f.addedAt DESC")
            .Bind("$key", key)
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    public static async Task<List<MovieEntity>> SearchHistoryAsync(
        SqliteConnection connection,
        string key,
        long profileId,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT m.* FROM movies m INNER JOIN watch_history h ON h.itemId = m.id AND h.mediaType = 'MOVIE' " +
                $"WHERE h.profileId = $profileId AND m.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                "AND m.nameKey LIKE '%' || $key || '%' ORDER BY h.watchedAt DESC")
            .Bind("$key", key)
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    public static Task<List<MovieEntity>> PagingFavoritesAsync(
        SqliteConnection connection,
        long profileId,
        CancellationToken ct = default) =>
        QueryMoviesAsync(
            connection,
            "SELECT m.* FROM movies m INNER JOIN favorites f ON f.itemId = m.id AND f.mediaType = 'MOVIE' WHERE f.profileId = $profileId ORDER BY f.addedAt DESC",
            ct,
            ("$profileId", profileId));

    public static Task<int> CountFavoritesAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection
                .Command(
                    "SELECT COUNT(*) FROM favorites f INNER JOIN movies m ON m.id = f.itemId " +
                    $"WHERE f.profileId = $profileId AND f.mediaType = 'MOVIE' AND m.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})")
                .Bind("$profileId", profileId)
                .BindList("sourceIds", sourceIds),
            ct);

    /// <summary>History rail count, joined to movies so it can honor the active-playlist filter.</summary>
    public static Task<int> CountHistoryAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection
                .Command(
                    "SELECT COUNT(*) FROM watch_history h INNER JOIN movies m ON m.id = h.itemId " +
                    $"WHERE h.profileId = $profileId AND h.mediaType = 'MOVIE' AND m.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})")
                .Bind("$profileId", profileId)
                .BindList("sourceIds", sourceIds),
            ct);

    /// <summary><c>countFavorites</c> without the films filed under <paramref name="excluded"/> (locked categories).</summary>
    public static Task<int> CountFavoritesExcludingAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<long> excluded,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection
                .Command(
                    "SELECT COUNT(*) FROM favorites f INNER JOIN movies m ON m.id = f.itemId " +
                    $"WHERE f.profileId = $profileId AND f.mediaType = 'MOVIE' AND m.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                    $"AND (m.categoryId IS NULL OR m.categoryId NOT IN ({MobileSql.InList("excluded", excluded.Count)}))")
                .Bind("$profileId", profileId)
                .BindList("sourceIds", sourceIds)
                .BindList("excluded", excluded),
            ct);

    /// <summary><c>countHistory</c> without the films filed under <paramref name="excluded"/> (locked categories).</summary>
    public static Task<int> CountHistoryExcludingAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<long> excluded,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection
                .Command(
                    "SELECT COUNT(*) FROM watch_history h INNER JOIN movies m ON m.id = h.itemId " +
                    $"WHERE h.profileId = $profileId AND h.mediaType = 'MOVIE' AND m.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                    $"AND (m.categoryId IS NULL OR m.categoryId NOT IN ({MobileSql.InList("excluded", excluded.Count)}))")
                .Bind("$profileId", profileId)
                .BindList("sourceIds", sourceIds)
                .BindList("excluded", excluded),
            ct);

    public static async Task<List<MovieEntity>> PagingHistoryAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT m.* FROM movies m " +
                "INNER JOIN watch_history h ON h.itemId = m.id AND h.mediaType = 'MOVIE' " +
                $"WHERE h.profileId = $profileId AND m.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) ORDER BY h.watchedAt DESC")
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    /// <summary>Recently-watched / continue-watching row at the top of Movies.</summary>
    public static Task<List<MovieEntity>> RecentlyWatchedAsync(
        SqliteConnection connection,
        long profileId,
        int limit,
        CancellationToken ct = default) =>
        QueryMoviesAsync(
            connection,
            "SELECT m.* FROM movies m INNER JOIN watch_history h ON h.itemId = m.id AND h.mediaType = 'MOVIE' WHERE h.profileId = $profileId ORDER BY h.watchedAt DESC LIMIT $limit",
            ct,
            ("$profileId", profileId),
            ("$limit", limit));

    /// <summary>Search "Continue" chip: recently-watched snapshot, scoped to the active sources.</summary>
    public static async Task<List<MovieEntity>> RecentlyWatchedSnapshotAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT m.* FROM movies m " +
                "INNER JOIN watch_history h ON h.itemId = m.id AND h.mediaType = 'MOVIE' " +
                $"WHERE h.profileId = $profileId AND m.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) ORDER BY h.watchedAt DESC LIMIT $limit")
            .Bind("$profileId", profileId)
            .Bind("$limit", limit)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    /// <summary>Search "Unwatched" chip: favourite movies with no watch-history row (bounded by favourites).</summary>
    public static async Task<List<MovieEntity>> UnwatchedFavoritesAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT m.* FROM movies m " +
                "INNER JOIN favorites f ON f.itemId = m.id AND f.mediaType = 'MOVIE' AND f.profileId = $profileId " +
                "LEFT JOIN watch_history h ON h.itemId = m.id AND h.mediaType = 'MOVIE' AND h.profileId = $profileId " +
                $"WHERE m.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND h.itemId IS NULL ORDER BY f.addedAt DESC LIMIT $limit")
            .Bind("$profileId", profileId)
            .Bind("$limit", limit)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    // --- Helpers ---

    private static SqliteCommand BindMovie(SqliteCommand command, MovieEntity movie) => command
        .Bind("$id", movie.Id == 0 ? null : movie.Id)
        .Bind("$sourceId", movie.SourceId)
        .Bind("$categoryId", movie.CategoryId)
        .Bind("$name", movie.Name)
        .Bind("$posterUrl", movie.PosterUrl)
        .Bind("$backdropUrl", movie.BackdropUrl)
        .Bind("$year", movie.Year)
        .Bind("$rating", movie.Rating)
        .Bind("$durationSecs", movie.DurationSecs)
        .Bind("$plot", movie.Plot)
        .Bind("$streamUrl", movie.StreamUrl)
        .Bind("$containerExt", movie.ContainerExt)
        .Bind("$remoteId", movie.RemoteId)
        .Bind("$addedAt", movie.AddedAt)
        .Bind("$sortOrder", movie.SortOrder)
        .Bind("$httpHeaders", movie.HttpHeaders)
        .Bind("$drmConfig", movie.DrmConfig)
        .Bind("$manifestType", movie.ManifestType)
        .Bind("$contentHash", movie.ContentHash)
        .Bind("$canonicalTitle", movie.CanonicalTitle)
        .Bind("$titleSignature", movie.TitleSignature)
        .Bind("$parsedYear", movie.ParsedYear)
        .Bind("$providerLanguage", movie.ProviderLanguage)
        .Bind("$qualityRank", movie.QualityRank)
        .Bind("$advertisedCapabilities", movie.AdvertisedCapabilities)
        .Bind("$nameKey", movie.NameKey);

    private static async Task<List<MovieEntity>> QueryMoviesAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.Command(sql);
        foreach (var (name, value) in parameters)
        {
            command.Bind(name, value);
        }

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Movie query filtered by an <c>IN (…)</c> source list; <paramref name="sql"/> carries the list as
    /// a <c>{0}</c> placeholder so the WHERE and ORDER BY stay the caller's exact text.
    /// </summary>
    private static async Task<List<MovieEntity>> QueryMoviesInSourcesAsync(
        SqliteConnection connection,
        string sql,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = connection
            .Command(string.Format(System.Globalization.CultureInfo.InvariantCulture, sql, MobileSql.InList("sourceIds", sourceIds.Count)))
            .BindList("sourceIds", sourceIds);
        foreach (var (name, value) in parameters)
        {
            command.Bind(name, value);
        }

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    private static async Task<List<MovieEntity>> QueryManualCategoryAsync(
        SqliteConnection connection,
        long categoryId,
        long profileId,
        string contextKey,
        bool alpha,
        int? limit,
        CancellationToken ct)
    {
        var sql = limit is null ? ManualCategorySql : $"{ManualCategorySql} LIMIT $limit";
        await using var command = connection
            .Command(sql)
            .Bind("$categoryId", categoryId)
            .Bind("$profileId", profileId)
            .Bind("$contextKey", contextKey)
            .Bind("$alpha", alpha);
        if (limit is { } rowLimit)
        {
            command.Bind("$limit", rowLimit);
        }

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    private static async Task<List<MovieEntity>> QueryManualFavoritesAsync(
        SqliteConnection connection,
        long profileId,
        string contextKey,
        IReadOnlyList<long> sourceIds,
        int? limit,
        CancellationToken ct)
    {
        var sql = limit is null
            ? ManualFavoritesSql(sourceIds.Count)
            : $"{ManualFavoritesSql(sourceIds.Count)} LIMIT $limit";
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .Bind("$contextKey", contextKey)
            .BindList("sourceIds", sourceIds);
        if (limit is { } rowLimit)
        {
            command.Bind("$limit", rowLimit);
        }

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadMoviesAsync(reader, ct).ConfigureAwait(false);
    }

    private static async Task<List<MovieEntity>> ReadMoviesAsync(SqliteDataReader reader, CancellationToken ct)
    {
        var rows = new List<MovieEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapMovie(reader));
        }

        return rows;
    }

    private static async Task<List<CategoryItemCount>> ReadCategoryItemCountsAsync(SqliteDataReader reader, CancellationToken ct)
    {
        var rows = new List<CategoryItemCount>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            // COUNT(*) is a long in SQLite; Room casts it to Int.
            rows.Add(new CategoryItemCount(reader.GetInt64(0), (int)reader.GetInt64(1)));
        }

        return rows;
    }

    private static async Task<List<TrendingCatalogRow>> ReadTrendingRowsAsync(SqliteDataReader reader, CancellationToken ct)
    {
        var rows = new List<TrendingCatalogRow>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new TrendingCatalogRow(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetNullableInt64(2),
                reader.GetString(3),
                reader.GetNullableInt32(4),
                reader.GetNullableString(5),
                reader.GetInt32(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetNullableInt32(9),
                reader.GetNullableString(10),
                reader.GetInt32(11),
                reader.GetNullableString(12)));
        }

        return rows;
    }

    private static async Task<int> ReadCountAsync(SqliteCommand command, CancellationToken ct)
    {
        await using (command)
        {
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
