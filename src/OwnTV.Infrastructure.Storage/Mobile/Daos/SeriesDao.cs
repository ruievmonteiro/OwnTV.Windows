using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>Per-series stored season total (seasons the provider actually advertised).</summary>
public sealed record SeriesSeasonCountRow(long SeriesId, int SeasonCount);

/// <summary>
/// Mobile <c>SeriesDao</c> — series browsing plus the Show → Season → Episode hierarchy. Room
/// <c>Flow</c> and <c>PagingSource</c> methods are snapshot reads on Windows: this layer has no Room
/// observer, so observing is a consumer concern and the SQL, filters and ordering stay the ones Room
/// executes.
/// </summary>
public static class SeriesDao
{
    /// <summary>Room's <c>PARKED_SORT_ORDER</c>: where a range parks its rows until the batch ends.</summary>
    private const int ParkedSortOrder = 1_000_000_000;

    // Column lists in the exact order of the room-57 CREATE TABLE statements.
    private const string InsertColumns =
        "`id`, `sourceId`, `categoryId`, `name`, `posterUrl`, `backdropUrl`, `year`, `rating`, " +
        "`plot`, `remoteId`, `sortOrder`, `contentHash`, `addedAt`, `episodesSyncedAt`, " +
        "`canonicalTitle`, `titleSignature`, `parsedYear`, `providerLanguage`, `qualityRank`, " +
        "`advertisedCapabilities`, `nameKey`";

    private const string InsertValues =
        "$id, $sourceId, $categoryId, $name, $posterUrl, $backdropUrl, $year, $rating, " +
        "$plot, $remoteId, $sortOrder, $contentHash, $addedAt, $episodesSyncedAt, " +
        "$canonicalTitle, $titleSignature, $parsedYear, $providerLanguage, $qualityRank, " +
        "$advertisedCapabilities, $nameKey";

    // Every column except the auto-generated primary key.
    private const string UpdateColumns =
        "`sourceId` = $sourceId, `categoryId` = $categoryId, `name` = $name, " +
        "`posterUrl` = $posterUrl, `backdropUrl` = $backdropUrl, `year` = $year, `rating` = $rating, " +
        "`plot` = $plot, `remoteId` = $remoteId, `sortOrder` = $sortOrder, " +
        "`contentHash` = $contentHash, `addedAt` = $addedAt, " +
        "`episodesSyncedAt` = $episodesSyncedAt, `canonicalTitle` = $canonicalTitle, " +
        "`titleSignature` = $titleSignature, `parsedYear` = $parsedYear, " +
        "`providerLanguage` = $providerLanguage, `qualityRank` = $qualityRank, " +
        "`advertisedCapabilities` = $advertisedCapabilities, `nameKey` = $nameKey";

    private const string UpsertSql =
        $"INSERT OR REPLACE INTO series ({InsertColumns}) VALUES ({InsertValues})";

    private const string InsertIgnoreSql =
        $"INSERT OR IGNORE INTO series ({InsertColumns}) VALUES ({InsertValues})";

    private const string UpdateSql = $"UPDATE series SET {UpdateColumns} WHERE id = $id";

    private const string SeasonInsertColumns = "`id`, `seriesId`, `seasonNumber`, `name`, `remoteId`";

    private const string SeasonInsertValues = "$id, $seriesId, $seasonNumber, $name, $remoteId";

    private const string UpsertSeasonSql =
        $"INSERT OR REPLACE INTO seasons ({SeasonInsertColumns}) VALUES ({SeasonInsertValues})";

    private const string EpisodeInsertColumns =
        "`id`, `seriesId`, `seasonId`, `seasonNumber`, `episodeNumber`, `name`, `plot`, " +
        "`streamUrl`, `durationSecs`, `containerExt`, `remoteId`, `httpHeaders`, `drmConfig`, " +
        "`manifestType`, `airDateMs`, `imageUrl`";

    private const string EpisodeInsertValues =
        "$id, $seriesId, $seasonId, $seasonNumber, $episodeNumber, $name, $plot, " +
        "$streamUrl, $durationSecs, $containerExt, $remoteId, $httpHeaders, $drmConfig, " +
        "$manifestType, $airDateMs, $imageUrl";

    // Every episode column except the auto-generated primary key.
    private const string EpisodeUpdateColumns =
        "`seriesId` = $seriesId, `seasonId` = $seasonId, `seasonNumber` = $seasonNumber, " +
        "`episodeNumber` = $episodeNumber, `name` = $name, `plot` = $plot, " +
        "`streamUrl` = $streamUrl, `durationSecs` = $durationSecs, " +
        "`containerExt` = $containerExt, `remoteId` = $remoteId, " +
        "`httpHeaders` = $httpHeaders, `drmConfig` = $drmConfig, " +
        "`manifestType` = $manifestType, `airDateMs` = $airDateMs, `imageUrl` = $imageUrl";

    private const string UpsertEpisodeSql =
        $"INSERT OR REPLACE INTO episodes ({EpisodeInsertColumns}) VALUES ({EpisodeInsertValues})";

    private const string UpdateEpisodeSql =
        $"UPDATE episodes SET {EpisodeUpdateColumns} WHERE id = $id";

    /// <summary>Manual-order snapshot; identical to the paging query apart from the caller's limit.</summary>
    private const string ManualCategorySql = """
        WITH base AS (SELECT s.id AS id, s.sortOrder AS so, s.name AS nm, s.nameKey AS nk, 0 AS mp, o.position AS pos
            FROM series s
            LEFT JOIN content_order o ON o.itemId = s.id AND o.profileId = $profileId AND o.mediaType = 'SERIES' AND o.contextKey = $contextKey
            WHERE s.categoryId = $categoryId),
        slots AS (SELECT id, pos - (ROW_NUMBER() OVER (ORDER BY pos, id) - 1) AS slot, 0 AS grp, pos AS tie FROM base WHERE pos IS NOT NULL
            UNION ALL SELECT id, ROW_NUMBER() OVER (ORDER BY CASE WHEN $alpha THEN nk END, mp, so, nm) - 1 AS slot, 1 AS grp, 0 AS tie FROM base WHERE pos IS NULL)
        SELECT s.* FROM series s INNER JOIN slots sl ON sl.id = s.id ORDER BY sl.slot, sl.grp, sl.tie
        """;

    private static string ManualFavoritesSql(int sourceCount) => $"""
        SELECT s.* FROM series s
            INNER JOIN favorites f ON f.itemId = s.id AND f.mediaType = 'SERIES'
            LEFT JOIN content_order o ON o.itemId = s.id AND o.profileId = $profileId AND o.mediaType = 'SERIES' AND o.contextKey = $contextKey
            WHERE f.profileId = $profileId AND s.sourceId IN ({MobileSql.InList("sourceIds", sourceCount)})
            ORDER BY (CASE WHEN o.position IS NULL THEN 1 ELSE 0 END), o.position, f.addedAt DESC
        """;

    // --- Series writes ---

    public static async Task<List<long>> UpsertSeriesNormalizedAsync(
        SqliteConnection connection,
        IReadOnlyList<SeriesEntity> series,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(series);

        var rowIds = new List<long>(series.Count);
        foreach (var item in series)
        {
            await using var command = BindSeries(connection.Command(UpsertSql), item);
            rowIds.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return rowIds;
    }

    /// <summary>
    /// Mobile <c>upsertSeries</c> re-derives the provider-catalogue metadata before the write
    /// (<c>withProviderCatalogMetadata</c>). That parser belongs to the catalog layer, not to this
    /// persistence port, so callers must hand over entities that already carry it.
    /// </summary>
    public static Task<List<long>> UpsertSeriesAsync(
        SqliteConnection connection,
        IReadOnlyList<SeriesEntity> series,
        CancellationToken ct = default) =>
        UpsertSeriesNormalizedAsync(connection, series, ct);

    public static async Task<List<long>> InsertSeriesNormalizedAsync(
        SqliteConnection connection,
        IReadOnlyList<SeriesEntity> series,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(series);

        var rowIds = new List<long>(series.Count);
        foreach (var item in series)
        {
            await using var command = BindSeries(connection.Command(InsertIgnoreSql), item);
            rowIds.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return rowIds;
    }

    /// <summary>See <see cref="UpsertSeriesAsync"/>: the metadata parser is a catalog-layer concern.</summary>
    public static Task<List<long>> InsertSeriesAsync(
        SqliteConnection connection,
        IReadOnlyList<SeriesEntity> series,
        CancellationToken ct = default) =>
        InsertSeriesNormalizedAsync(connection, series, ct);

    /// <summary>Like <c>upsertSeries</c> but returns the row ids — the M3U import needs them for episodes.</summary>
    public static Task<List<long>> UpsertSeriesReturnIdsNormalizedAsync(
        SqliteConnection connection,
        IReadOnlyList<SeriesEntity> series,
        CancellationToken ct = default) =>
        UpsertSeriesNormalizedAsync(connection, series, ct);

    /// <summary>See <see cref="UpsertSeriesAsync"/>: the metadata parser is a catalog-layer concern.</summary>
    public static Task<List<long>> UpsertSeriesReturnIdsAsync(
        SqliteConnection connection,
        IReadOnlyList<SeriesEntity> series,
        CancellationToken ct = default) =>
        UpsertSeriesReturnIdsNormalizedAsync(connection, series, ct);

    /// <summary>Like <c>upsertSeasons</c> but returns the row ids — the M3U import needs them for episodes.</summary>
    public static async Task<List<long>> UpsertSeasonsReturnIdsAsync(
        SqliteConnection connection,
        IReadOnlyList<SeasonEntity> seasons,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(seasons);

        var rowIds = new List<long>(seasons.Count);
        foreach (var season in seasons)
        {
            await using var command = connection
                .Command(UpsertSeasonSql)
                .Bind("$id", season.Id == 0 ? null : season.Id)
                .Bind("$seriesId", season.SeriesId)
                .Bind("$seasonNumber", season.SeasonNumber)
                .Bind("$name", season.Name)
                .Bind("$remoteId", season.RemoteId);
            rowIds.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return rowIds;
    }

    public static async Task UpdateSeriesNormalizedAsync(
        SqliteConnection connection,
        IReadOnlyList<SeriesEntity> series,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(series);

        foreach (var item in series)
        {
            await using var command = BindSeries(connection.Command(UpdateSql), item);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>See <see cref="UpsertSeriesAsync"/>: the metadata parser is a catalog-layer concern.</summary>
    public static Task UpdateSeriesAsync(
        SqliteConnection connection,
        IReadOnlyList<SeriesEntity> series,
        CancellationToken ct = default) =>
        UpdateSeriesNormalizedAsync(connection, series, ct);

    public static async Task ClearSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM series WHERE sourceId = $sourceId")
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // --- Series reads ---

    public static async Task<SeriesEntity?> GetSeriesByIdAsync(
        SqliteConnection connection,
        long id,
        CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM series WHERE id = $id").Bind("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapSeries(reader) : null;
    }

    public static async Task<List<SeriesEntity>> GetSeriesByIdsAsync(
        SqliteConnection connection,
        IReadOnlyList<long> ids,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT * FROM series WHERE id IN ({MobileSql.InList("ids", ids.Count)})")
            .BindList("ids", ids);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    // --- Stable-key lookups (Backup & Restore resolution: content ids change on re-sync) ---

    public static async Task<SeriesEntity?> FindSeriesByRemoteAsync(
        SqliteConnection connection,
        long sourceId,
        string remoteId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM series WHERE sourceId = $sourceId AND remoteId = $remoteId LIMIT 1")
            .Bind("$sourceId", sourceId)
            .Bind("$remoteId", remoteId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapSeries(reader) : null;
    }

    public static async Task<List<string>> RemoteIdsForSourceAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT remoteId FROM series WHERE sourceId = $sourceId AND remoteId IS NOT NULL")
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
            .Command("SELECT remoteId, id, contentHash, sortOrder FROM series WHERE sourceId = $sourceId AND remoteId IS NOT NULL")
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
            .Command("UPDATE series SET sortOrder = $sortOrder WHERE id = $id")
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
            .Command("UPDATE series SET sortOrder = sortOrder + $delta WHERE sourceId = $sourceId AND sortOrder BETWEEN $fromSortOrder AND $toSortOrder")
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
            .Command("UPDATE series SET sortOrder = sortOrder - $parked WHERE sourceId = $sourceId AND sortOrder >= $parked / 2")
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
            .Command($"DELETE FROM series WHERE sourceId = $sourceId AND remoteId IN ({MobileSql.InList("remoteIds", remoteIds.Count)})")
            .Bind("$sourceId", sourceId)
            .BindList("remoteIds", remoteIds);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // --- Re-sync delta check (Stalker paged catalogs): skip unchanged categories ---

    public static async Task<List<CategoryItemCount>> CountsByCategoryOnceAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT categoryId, COUNT(*) AS itemCount FROM series WHERE sourceId = $sourceId AND categoryId IS NOT NULL GROUP BY categoryId")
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
            .Command("SELECT remoteId FROM series WHERE sourceId = $sourceId AND categoryId = $categoryId AND remoteId IS NOT NULL")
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

    /// <summary>Prune scope for the per-category sync fallback — see <c>MovieDao.remoteIdsInCategories</c>.</summary>
    public static async Task<List<string>> RemoteIdsInCategoriesAsync(
        SqliteConnection connection,
        long sourceId,
        IReadOnlyList<long> categoryIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT remoteId FROM series WHERE sourceId = $sourceId AND categoryId IN ({MobileSql.InList("categoryIds", categoryIds.Count)}) AND remoteId IS NOT NULL")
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
    public static Task<SeriesEntity?> FindSeriesByNameAsync(
        SqliteConnection connection,
        long sourceId,
        string name,
        CancellationToken ct = default) =>
        FindSeriesByNameByKeyAsync(connection, sourceId, MobileText.NameKey(name), name, ct);

    public static async Task<SeriesEntity?> FindSeriesByNameByKeyAsync(
        SqliteConnection connection,
        long sourceId,
        string key,
        string name,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM series WHERE sourceId = $sourceId AND nameKey = $key AND name = $name LIMIT 1")
            .Bind("$sourceId", sourceId)
            .Bind("$key", key)
            .Bind("$name", name);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapSeries(reader) : null;
    }

    public static async Task<EpisodeEntity?> FindEpisodeByRemoteAsync(
        SqliteConnection connection,
        long seriesId,
        string remoteId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM episodes WHERE seriesId = $seriesId AND remoteId = $remoteId LIMIT 1")
            .Bind("$seriesId", seriesId)
            .Bind("$remoteId", remoteId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapEpisode(reader) : null;
    }

    public static async Task<EpisodeEntity?> FindEpisodeByNumberAsync(
        SqliteConnection connection,
        long seriesId,
        int season,
        int episode,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM episodes WHERE seriesId = $seriesId AND seasonNumber = $season AND episodeNumber = $episode LIMIT 1")
            .Bind("$seriesId", seriesId)
            .Bind("$season", season)
            .Bind("$episode", episode);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapEpisode(reader) : null;
    }

    // --- Paging snapshots (`PagingSource` in Mobile) ---

    public static Task<List<SeriesEntity>> PagingByCategoryAsync(
        SqliteConnection connection,
        long categoryId,
        CancellationToken ct = default) =>
        QuerySeriesAsync(
            connection,
            "SELECT * FROM series WHERE categoryId = $categoryId ORDER BY sortOrder ASC, name ASC",
            ct,
            ("$categoryId", categoryId));

    public static Task<List<SeriesEntity>> PagingByCategoryAlphaAsync(
        SqliteConnection connection,
        long categoryId,
        CancellationToken ct = default) =>
        QuerySeriesAsync(
            connection,
            "SELECT * FROM series WHERE categoryId = $categoryId ORDER BY nameKey ASC, name ASC",
            ct,
            ("$categoryId", categoryId));

    public static Task<List<SeriesEntity>> PagingAllAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        QuerySeriesInSourcesAsync(connection, "SELECT * FROM series WHERE sourceId IN ({0}) ORDER BY nameKey ASC, name ASC", sourceIds, ct);

    public static Task<List<SeriesEntity>> PagingAllOriginalAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        QuerySeriesInSourcesAsync(connection, "SELECT * FROM series WHERE sourceId IN ({0}) ORDER BY sourceId ASC, sortOrder ASC, name ASC", sourceIds, ct);

    // Highest provider rating first; unrated (NULL) sink to the bottom (SQLite sorts NULL last in DESC).
    public static Task<List<SeriesEntity>> PagingAllRatingAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        QuerySeriesInSourcesAsync(connection, "SELECT * FROM series WHERE sourceId IN ({0}) ORDER BY rating DESC, name ASC", sourceIds, ct);

    public static Task<List<SeriesEntity>> PagingByCategoryRatingAsync(
        SqliteConnection connection,
        long categoryId,
        CancellationToken ct = default) =>
        QuerySeriesAsync(
            connection,
            "SELECT * FROM series WHERE categoryId = $categoryId ORDER BY rating DESC, name ASC",
            ct,
            ("$categoryId", categoryId));

    // Date added / last modification (newest first). NULLs sort lowest, then sortOrder DESC.
    public static Task<List<SeriesEntity>> PagingAllDateAddedAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        QuerySeriesInSourcesAsync(connection, "SELECT * FROM series WHERE sourceId IN ({0}) ORDER BY addedAt DESC, sortOrder DESC, id DESC", sourceIds, ct);

    public static Task<List<SeriesEntity>> PagingByCategoryDateAddedAsync(
        SqliteConnection connection,
        long categoryId,
        CancellationToken ct = default) =>
        QuerySeriesAsync(
            connection,
            "SELECT * FROM series WHERE categoryId = $categoryId ORDER BY addedAt DESC, sortOrder DESC, id DESC",
            ct,
            ("$categoryId", categoryId));

    public static async Task<List<SeriesEntity>> SearchAllDateAddedAsync(
        SqliteConnection connection,
        string key,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT * FROM series WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND nameKey LIKE '%' || $key || '%' ORDER BY addedAt DESC, sortOrder DESC, id DESC")
            .Bind("$key", key)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    public static async Task<List<SeriesEntity>> SearchInCategoryDateAddedAsync(
        SqliteConnection connection,
        string key,
        long categoryId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM series WHERE categoryId = $categoryId AND nameKey LIKE '%' || $key || '%' ORDER BY addedAt DESC, sortOrder DESC, id DESC")
            .Bind("$key", key)
            .Bind("$categoryId", categoryId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    // --- Manual order (Move) ---

    /// <summary>
    /// Moved rows keep their saved position; the rest follow <paramref name="alpha"/> (A–Z) or the
    /// playlist order around them — the same rule as <c>placePinned</c> for categories.
    /// </summary>
    public static Task<List<SeriesEntity>> PagingByCategoryManualAsync(
        SqliteConnection connection,
        long categoryId,
        long profileId,
        string contextKey,
        bool alpha,
        CancellationToken ct = default) =>
        QueryManualCategoryAsync(connection, categoryId, profileId, contextKey, alpha, null, ct);

    public static Task<List<SeriesEntity>> PagingFavoritesManualAsync(
        SqliteConnection connection,
        long profileId,
        string contextKey,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        QueryManualFavoritesAsync(connection, profileId, contextKey, sourceIds, null, ct);

    public static Task<List<SeriesEntity>> SnapshotByCategoryManualAsync(
        SqliteConnection connection,
        long categoryId,
        long profileId,
        string contextKey,
        bool alpha,
        int limit,
        CancellationToken ct = default) =>
        QueryManualCategoryAsync(connection, categoryId, profileId, contextKey, alpha, limit, ct);

    public static Task<List<SeriesEntity>> SnapshotFavoritesManualAsync(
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
            connection.Command("SELECT COUNT(*) FROM series WHERE categoryId = $categoryId").Bind("$categoryId", categoryId),
            ct);

    /// <summary>Every category of <paramref name="sourceIds"/> at once — the counts beside each category.</summary>
    public static async Task<List<CategoryItemCount>> ObserveCountsByCategoryAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT categoryId, COUNT(*) AS itemCount FROM series WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND categoryId IS NOT NULL GROUP BY categoryId")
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
                .Command($"SELECT COUNT(*) FROM series WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})")
                .BindList("sourceIds", sourceIds),
            ct);

    /// <summary>"All Series" count with hidden categories excluded (matches the filtered ALL list).</summary>
    public static Task<int> CountAllExcludingAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<long> excludedCategoryIds,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection
                .Command(
                    $"SELECT COUNT(*) FROM series WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                    $"AND (categoryId IS NULL OR categoryId NOT IN ({MobileSql.InList("excludedCategoryIds", excludedCategoryIds.Count)}))")
                .BindList("sourceIds", sourceIds)
                .BindList("excludedCategoryIds", excludedCategoryIds),
            ct);

    public static Task<int> CountForSourceOnceAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection.Command("SELECT COUNT(*) FROM series WHERE sourceId = $sourceId").Bind("$sourceId", sourceId),
            ct);

    // --- Trending ---

    public static Task<List<SeriesEntity>> TrendingMetadataBackfillAsync(
        SqliteConnection connection,
        long sourceId,
        int limit,
        CancellationToken ct = default) =>
        QuerySeriesAsync(
            connection,
            "SELECT * FROM series WHERE sourceId = $sourceId AND titleSignature = '' LIMIT $limit",
            ct,
            ("$sourceId", sourceId),
            ("$limit", limit));

    public static Task<int> TrendingMetadataBackfillCountAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection
                .Command("SELECT COUNT(*) FROM series WHERE sourceId = $sourceId AND titleSignature = ''")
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
                $"titleSignature, parsedYear, providerLanguage, qualityRank, advertisedCapabilities FROM series " +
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
                "titleSignature, parsedYear, providerLanguage, qualityRank, advertisedCapabilities FROM series " +
                "WHERE sourceId = $sourceId AND id IN " +
                "(SELECT rowid FROM series_fts WHERE series_fts MATCH $ftsQuery) " +
                "ORDER BY sortOrder ASC, name ASC, id ASC LIMIT $limit")
            .Bind("$sourceId", sourceId)
            .Bind("$ftsQuery", ftsQuery)
            .Bind("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadTrendingRowsAsync(reader, ct).ConfigureAwait(false);
    }

    // --- Search ---

    public static async Task<List<SeriesEntity>> SearchAsync(
        SqliteConnection connection,
        string query,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                $"SELECT * FROM series WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                "AND id IN (SELECT rowid FROM series_fts WHERE series_fts MATCH $query) ORDER BY nameKey ASC, name ASC")
            .Bind("$query", query)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    // --- Inline folder-scoped search (substring) ---

    public static Task<List<SeriesEntity>> SearchAllAsync(
        SqliteConnection connection,
        string key,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        QuerySeriesInSourcesAsync(
            connection,
            "SELECT * FROM series WHERE sourceId IN ({0}) AND nameKey LIKE '%' || $key || '%' ORDER BY nameKey ASC, name ASC",
            sourceIds,
            ct,
            ("$key", key));

    public static Task<List<SeriesEntity>> SearchInCategoryAsync(
        SqliteConnection connection,
        string key,
        long categoryId,
        CancellationToken ct = default) =>
        QuerySeriesAsync(
            connection,
            "SELECT * FROM series WHERE categoryId = $categoryId AND nameKey LIKE '%' || $key || '%' ORDER BY sortOrder ASC, name ASC",
            ct,
            ("$key", key),
            ("$categoryId", categoryId));

    /// <summary>Bounded list for global search (across all of a profile's sources).</summary>
    public static async Task<List<SeriesEntity>> SearchListAsync(
        SqliteConnection connection,
        string key,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT * FROM series WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND nameKey LIKE '%' || $key || '%' ORDER BY nameKey ASC, name ASC LIMIT $limit")
            .Bind("$key", key)
            .Bind("$limit", limit)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    /// <summary>FTS-backed bounded list for global as-you-type search (see <c>MovieDao.searchListFts</c>).</summary>
    public static async Task<List<SeriesEntity>> SearchListFtsAsync(
        SqliteConnection connection,
        string ftsQuery,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                $"SELECT * FROM series WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                "AND id IN (SELECT rowid FROM series_fts WHERE series_fts MATCH $ftsQuery) ORDER BY nameKey ASC, name ASC LIMIT $limit")
            .Bind("$ftsQuery", ftsQuery)
            .Bind("$limit", limit)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    public static async Task<List<SeriesEntity>> SearchFavoritesAsync(
        SqliteConnection connection,
        string key,
        long profileId,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT s.* FROM series s INNER JOIN favorites f ON f.itemId = s.id AND f.mediaType = 'SERIES' " +
                $"WHERE f.profileId = $profileId AND s.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                "AND s.nameKey LIKE '%' || $key || '%' ORDER BY f.addedAt DESC")
            .Bind("$key", key)
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    public static Task<List<SeriesEntity>> PagingFavoritesAsync(
        SqliteConnection connection,
        long profileId,
        CancellationToken ct = default) =>
        QuerySeriesAsync(
            connection,
            "SELECT s.* FROM series s INNER JOIN favorites f ON f.itemId = s.id AND f.mediaType = 'SERIES' WHERE f.profileId = $profileId ORDER BY f.addedAt DESC",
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
                    "SELECT COUNT(*) FROM favorites f INNER JOIN series s ON s.id = f.itemId " +
                    $"WHERE f.profileId = $profileId AND f.mediaType = 'SERIES' AND s.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})")
                .Bind("$profileId", profileId)
                .BindList("sourceIds", sourceIds),
            ct);

    /// <summary>History rail count, joined to series so it can honor the active-playlist filter.</summary>
    public static Task<int> CountHistoryAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection
                .Command(
                    "SELECT COUNT(*) FROM watch_history h INNER JOIN series s ON s.id = h.itemId " +
                    $"WHERE h.profileId = $profileId AND h.mediaType = 'SERIES' AND s.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})")
                .Bind("$profileId", profileId)
                .BindList("sourceIds", sourceIds),
            ct);

    /// <summary><c>countFavorites</c> without the shows filed under <paramref name="excluded"/> (locked categories).</summary>
    public static Task<int> CountFavoritesExcludingAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<long> excluded,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection
                .Command(
                    "SELECT COUNT(*) FROM favorites f INNER JOIN series s ON s.id = f.itemId " +
                    $"WHERE f.profileId = $profileId AND f.mediaType = 'SERIES' AND s.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                    $"AND (s.categoryId IS NULL OR s.categoryId NOT IN ({MobileSql.InList("excluded", excluded.Count)}))")
                .Bind("$profileId", profileId)
                .BindList("sourceIds", sourceIds)
                .BindList("excluded", excluded),
            ct);

    /// <summary><c>countHistory</c> without the shows filed under <paramref name="excluded"/> (locked categories).</summary>
    public static Task<int> CountHistoryExcludingAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<long> excluded,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection
                .Command(
                    "SELECT COUNT(*) FROM watch_history h INNER JOIN series s ON s.id = h.itemId " +
                    $"WHERE h.profileId = $profileId AND h.mediaType = 'SERIES' AND s.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                    $"AND (s.categoryId IS NULL OR s.categoryId NOT IN ({MobileSql.InList("excluded", excluded.Count)}))")
                .Bind("$profileId", profileId)
                .BindList("sourceIds", sourceIds)
                .BindList("excluded", excluded),
            ct);

    public static async Task<List<SeriesEntity>> PagingHistoryAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT s.* FROM series s INNER JOIN watch_history h ON h.itemId = s.id AND h.mediaType = 'SERIES' " +
                $"WHERE h.profileId = $profileId AND s.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) ORDER BY h.watchedAt DESC")
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    public static async Task<List<SeriesEntity>> SearchHistoryAsync(
        SqliteConnection connection,
        string key,
        long profileId,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT s.* FROM series s INNER JOIN watch_history h ON h.itemId = s.id AND h.mediaType = 'SERIES' " +
                $"WHERE h.profileId = $profileId AND s.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
                "AND s.nameKey LIKE '%' || $key || '%' ORDER BY h.watchedAt DESC")
            .Bind("$key", key)
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    /// <summary>Search "Continue" chip: recently-watched series snapshot (one-shot).</summary>
    public static async Task<List<SeriesEntity>> RecentlyWatchedSnapshotAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT s.* FROM series s INNER JOIN watch_history h ON h.itemId = s.id AND h.mediaType = 'SERIES' " +
                $"WHERE h.profileId = $profileId AND s.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) ORDER BY h.watchedAt DESC LIMIT $limit")
            .Bind("$profileId", profileId)
            .Bind("$limit", limit)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    /// <summary>Search "Unwatched" chip: favourite series with no watch-history row (bounded by favourites).</summary>
    public static async Task<List<SeriesEntity>> UnwatchedFavoritesAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT s.* FROM series s " +
                "INNER JOIN favorites f ON f.itemId = s.id AND f.mediaType = 'SERIES' AND f.profileId = $profileId " +
                "LEFT JOIN watch_history h ON h.itemId = s.id AND h.mediaType = 'SERIES' AND h.profileId = $profileId " +
                $"WHERE s.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND h.itemId IS NULL ORDER BY f.addedAt DESC LIMIT $limit")
            .Bind("$profileId", profileId)
            .Bind("$limit", limit)
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    // --- Seasons ---

    public static async Task<List<long>> UpsertSeasonsAsync(
        SqliteConnection connection,
        IReadOnlyList<SeasonEntity> seasons,
        CancellationToken ct = default) =>
        await UpsertSeasonsReturnIdsAsync(connection, seasons, ct).ConfigureAwait(false);

    public static async Task<List<SeasonEntity>> SeasonsAsync(
        SqliteConnection connection,
        long seriesId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM seasons WHERE seriesId = $seriesId ORDER BY seasonNumber ASC")
            .Bind("$seriesId", seriesId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SeasonEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapSeason(reader));
        }

        return rows;
    }

    // --- Episodes ---

    public static async Task<List<long>> UpsertEpisodesAsync(
        SqliteConnection connection,
        IReadOnlyList<EpisodeEntity> episodes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(episodes);

        var rowIds = new List<long>(episodes.Count);
        foreach (var episode in episodes)
        {
            await using var command = BindEpisode(connection.Command(UpsertEpisodeSql), episode);
            rowIds.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return rowIds;
    }

    public static async Task<EpisodeEntity?> GetEpisodeByIdAsync(
        SqliteConnection connection,
        long id,
        CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM episodes WHERE id = $id").Bind("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapEpisode(reader) : null;
    }

    public static Task<List<EpisodeEntity>> EpisodesBySeriesAsync(
        SqliteConnection connection,
        long seriesId,
        CancellationToken ct = default) =>
        QueryEpisodesAsync(connection, seriesId, ct);

    public static Task<int> EpisodeCountAsync(
        SqliteConnection connection,
        long seriesId,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection.Command("SELECT COUNT(*) FROM episodes WHERE seriesId = $seriesId").Bind("$seriesId", seriesId),
            ct);

    /// <summary>Provider seasons OwnTV has actually stored; specials (season 0) are not a season.</summary>
    public static Task<int> StoredSeasonCountAsync(
        SqliteConnection connection,
        long seriesId,
        CancellationToken ct = default) =>
        ReadCountAsync(
            connection
                .Command("SELECT COUNT(DISTINCT seasonNumber) FROM episodes WHERE seriesId = $seriesId AND seasonNumber > 0")
                .Bind("$seriesId", seriesId),
            ct);

    public static async Task<List<SeriesSeasonCountRow>> StoredSeasonCountsAsync(
        SqliteConnection connection,
        IReadOnlyList<long> seriesIds,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT seriesId, COUNT(DISTINCT seasonNumber) AS seasonCount FROM episodes " +
                $"WHERE seriesId IN ({MobileSql.InList("seriesIds", seriesIds.Count)}) AND seasonNumber > 0 GROUP BY seriesId")
            .BindList("seriesIds", seriesIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SeriesSeasonCountRow>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            // COUNT(DISTINCT …) is a long in SQLite; Room casts it to Int.
            rows.Add(new SeriesSeasonCountRow(reader.GetInt64(0), (int)reader.GetInt64(1)));
        }

        return rows;
    }

    public static async Task DeleteEpisodesAsync(SqliteConnection connection, long seriesId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM episodes WHERE seriesId = $seriesId")
            .Bind("$seriesId", seriesId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // --- Episode refresh ---

    /// <summary>
    /// The refresh path must preserve episode row ids: watch history, resume positions and
    /// next-episode autoplay all key on them, so a delete-then-reinsert would silently detach the
    /// user's progress on every refresh.
    /// </summary>
    public static Task<List<EpisodeEntity>> EpisodesBySeriesOnceAsync(
        SqliteConnection connection,
        long seriesId,
        CancellationToken ct = default) =>
        QueryEpisodesAsync(connection, seriesId, ct);

    public static async Task UpdateEpisodesAsync(
        SqliteConnection connection,
        IReadOnlyList<EpisodeEntity> episodes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(episodes);

        foreach (var episode in episodes)
        {
            await using var command = BindEpisode(connection.Command(UpdateEpisodeSql), episode);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public static async Task DeleteEpisodesByIdsAsync(
        SqliteConnection connection,
        IReadOnlyList<long> ids,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"DELETE FROM episodes WHERE id IN ({MobileSql.InList("ids", ids.Count)})")
            .BindList("ids", ids);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Stamps a show's episode cache as freshly loaded (epoch ms).</summary>
    public static async Task MarkEpisodesSyncedAsync(
        SqliteConnection connection,
        long seriesId,
        long at,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE series SET episodesSyncedAt = $at WHERE id = $seriesId")
            .Bind("$at", at)
            .Bind("$seriesId", seriesId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Invalidates every episode cache belonging to a source, so the next open of any of its shows
    /// re-fetches. The <c>!= 0</c> keeps this proportional to the shows actually opened rather than
    /// to the catalog, and makes the call a genuine no-op for M3U, whose shows are never stamped.
    /// </summary>
    public static async Task InvalidateEpisodeCachesAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE series SET episodesSyncedAt = 0 WHERE sourceId = $sourceId AND episodesSyncedAt != 0")
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task DeleteSeasonsAsync(SqliteConnection connection, long seriesId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM seasons WHERE seriesId = $seriesId")
            .Bind("$seriesId", seriesId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>One-time cleanup of pre-stable-key M3U rows (remoteId was always NULL).</summary>
    public static async Task DeleteNullRemoteIdsAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM series WHERE sourceId = $sourceId AND remoteId IS NULL")
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // --- Helpers ---

    private static SqliteCommand BindSeries(SqliteCommand command, SeriesEntity series) => command
        .Bind("$id", series.Id == 0 ? null : series.Id)
        .Bind("$sourceId", series.SourceId)
        .Bind("$categoryId", series.CategoryId)
        .Bind("$name", series.Name)
        .Bind("$posterUrl", series.PosterUrl)
        .Bind("$backdropUrl", series.BackdropUrl)
        .Bind("$year", series.Year)
        .Bind("$rating", series.Rating)
        .Bind("$plot", series.Plot)
        .Bind("$remoteId", series.RemoteId)
        .Bind("$sortOrder", series.SortOrder)
        .Bind("$contentHash", series.ContentHash)
        .Bind("$addedAt", series.AddedAt)
        .Bind("$episodesSyncedAt", series.EpisodesSyncedAt)
        .Bind("$canonicalTitle", series.CanonicalTitle)
        .Bind("$titleSignature", series.TitleSignature)
        .Bind("$parsedYear", series.ParsedYear)
        .Bind("$providerLanguage", series.ProviderLanguage)
        .Bind("$qualityRank", series.QualityRank)
        .Bind("$advertisedCapabilities", series.AdvertisedCapabilities)
        .Bind("$nameKey", series.NameKey);

    private static SqliteCommand BindEpisode(SqliteCommand command, EpisodeEntity episode) => command
        .Bind("$id", episode.Id == 0 ? null : episode.Id)
        .Bind("$seriesId", episode.SeriesId)
        .Bind("$seasonId", episode.SeasonId)
        .Bind("$seasonNumber", episode.SeasonNumber)
        .Bind("$episodeNumber", episode.EpisodeNumber)
        .Bind("$name", episode.Name)
        .Bind("$plot", episode.Plot)
        .Bind("$streamUrl", episode.StreamUrl)
        .Bind("$durationSecs", episode.DurationSecs)
        .Bind("$containerExt", episode.ContainerExt)
        .Bind("$remoteId", episode.RemoteId)
        .Bind("$httpHeaders", episode.HttpHeaders)
        .Bind("$drmConfig", episode.DrmConfig)
        .Bind("$manifestType", episode.ManifestType)
        .Bind("$airDateMs", episode.AirDateMs)
        .Bind("$imageUrl", episode.ImageUrl);

    private static async Task<List<SeriesEntity>> QuerySeriesAsync(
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
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Series query filtered by an <c>IN (…)</c> source list; <paramref name="sql"/> carries the list as
    /// a <c>{0}</c> placeholder so the WHERE and ORDER BY stay the caller's exact text.
    /// </summary>
    private static async Task<List<SeriesEntity>> QuerySeriesInSourcesAsync(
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
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    private static async Task<List<SeriesEntity>> QueryManualCategoryAsync(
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
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    private static async Task<List<SeriesEntity>> QueryManualFavoritesAsync(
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
        return await ReadSeriesAsync(reader, ct).ConfigureAwait(false);
    }

    private static async Task<List<EpisodeEntity>> QueryEpisodesAsync(
        SqliteConnection connection,
        long seriesId,
        CancellationToken ct)
    {
        await using var command = connection
            .Command("SELECT * FROM episodes WHERE seriesId = $seriesId ORDER BY seasonNumber ASC, episodeNumber ASC")
            .Bind("$seriesId", seriesId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<EpisodeEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapEpisode(reader));
        }

        return rows;
    }

    private static async Task<List<SeriesEntity>> ReadSeriesAsync(SqliteDataReader reader, CancellationToken ct)
    {
        var rows = new List<SeriesEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapSeries(reader));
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
