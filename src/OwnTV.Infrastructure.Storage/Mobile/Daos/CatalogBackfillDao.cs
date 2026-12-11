using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>CatalogBackfillDao</c>: the outstanding-page plan written by setup and drained in the
/// background or on demand. Flow-returning Room methods are snapshot reads here: WPF has no Room
/// <c>Flow</c>, so observing is a consumer concern and the SQL/projection stays identical.
/// </summary>
public static class CatalogBackfillDao
{
    private const string Columns =
        "`sourceId`, `mediaType`, `categoryRemoteId`, `categoryDbId`, `totalItems`, `maxPageItems`, " +
        "`nextPage`, `lastPage`, `sortBase`, `done`";

    private const string Values =
        "$sourceId, $mediaType, $categoryRemoteId, $categoryDbId, $totalItems, $maxPageItems, " +
        "$nextPage, $lastPage, $sortBase, $done";

    /// <summary>
    /// REPLACE, so re-planning a phase overwrites the previous plan for the same
    /// (source, type, category) instead of colliding on the primary key. A later sweep's totals are
    /// the truthful ones — the portal may have gained or lost items since.
    /// </summary>
    public static async Task UpsertAllAsync(SqliteConnection connection, IReadOnlyList<CatalogBackfillEntity> rows, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        foreach (var row in rows)
        {
            ArgumentNullException.ThrowIfNull(row);
            await using var command = connection
                .Command($"INSERT OR REPLACE INTO catalog_backfill ({Columns}) VALUES ({Values})")
                .Bind("$sourceId", row.SourceId)
                .Bind("$mediaType", MobileConverters.ToDb(row.MediaType))
                .Bind("$categoryRemoteId", row.CategoryRemoteId)
                .Bind("$categoryDbId", row.CategoryDbId)
                .Bind("$totalItems", row.TotalItems)
                .Bind("$maxPageItems", row.MaxPageItems)
                .Bind("$nextPage", row.NextPage)
                .Bind("$lastPage", row.LastPage)
                .Bind("$sortBase", row.SortBase)
                .Bind("$done", row.Done);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Every category of this phase still owing pages, in provider order so the backfill fills top-down.</summary>
    public static async Task<List<CatalogBackfillEntity>> PendingAsync(SqliteConnection connection, long sourceId, MediaType mediaType, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT * FROM catalog_backfill WHERE sourceId = $sourceId AND mediaType = $mediaType " +
                "AND done = 0 ORDER BY sortBase ASC")
            .Bind("$sourceId", sourceId)
            .Bind("$mediaType", MobileConverters.ToDb(mediaType));
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>One category's plan — the read-through path, when the user opens a category directly.</summary>
    public static async Task<CatalogBackfillEntity?> ForCategoryAsync(
        SqliteConnection connection,
        long sourceId,
        MediaType mediaType,
        string categoryRemoteId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT * FROM catalog_backfill WHERE sourceId = $sourceId AND mediaType = $mediaType " +
                "AND categoryRemoteId = $categoryRemoteId")
            .Bind("$sourceId", sourceId)
            .Bind("$mediaType", MobileConverters.ToDb(mediaType))
            .Bind("$categoryRemoteId", categoryRemoteId);
        var rows = await ReadAllAsync(command, ct).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <summary>
    /// One category's plan, found by the <em>local</em> row id. <see cref="ForCategoryAsync"/> keys on
    /// the portal's own id, which is what the drain works in; a browse screen only ever has the local
    /// <c>categories.id</c>.
    /// </summary>
    public static async Task<CatalogBackfillEntity?> ForCategoryDbIdAsync(SqliteConnection connection, long categoryDbId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM catalog_backfill WHERE categoryDbId = $categoryDbId LIMIT 1")
            .Bind("$categoryDbId", categoryDbId);
        var rows = await ReadAllAsync(command, ct).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <summary>
    /// Advance the cursor after a page lands. Separate from <see cref="MarkDoneAsync"/> so an
    /// interrupted drain resumes at the next unfetched page rather than restarting the category.
    /// </summary>
    public static async Task AdvanceAsync(
        SqliteConnection connection,
        long sourceId,
        MediaType mediaType,
        string categoryRemoteId,
        int nextPage,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "UPDATE catalog_backfill SET nextPage = $nextPage WHERE sourceId = $sourceId " +
                "AND mediaType = $mediaType AND categoryRemoteId = $categoryRemoteId")
            .Bind("$nextPage", nextPage)
            .Bind("$sourceId", sourceId)
            .Bind("$mediaType", MobileConverters.ToDb(mediaType))
            .Bind("$categoryRemoteId", categoryRemoteId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task MarkDoneAsync(SqliteConnection connection, long sourceId, MediaType mediaType, string categoryRemoteId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "UPDATE catalog_backfill SET done = 1, nextPage = lastPage + 1 WHERE sourceId = $sourceId " +
                "AND mediaType = $mediaType AND categoryRemoteId = $categoryRemoteId")
            .Bind("$sourceId", sourceId)
            .Bind("$mediaType", MobileConverters.ToDb(mediaType))
            .Bind("$categoryRemoteId", categoryRemoteId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Every category of this phase, finished or not — the reconciliation pass reads the done ones too.</summary>
    public static async Task<List<CatalogBackfillEntity>> AllAsync(SqliteConnection connection, long sourceId, MediaType mediaType, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT * FROM catalog_backfill WHERE sourceId = $sourceId AND mediaType = $mediaType " +
                "ORDER BY sortBase ASC")
            .Bind("$sourceId", sourceId)
            .Bind("$mediaType", MobileConverters.ToDb(mediaType));
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Put a finished category back in the queue from page 2 (the drain's reconciliation). Re-walking
    /// the short categories is what turns "I fetched every page" into "the rows are actually here".
    /// </summary>
    public static async Task ReopenAsync(SqliteConnection connection, long sourceId, MediaType mediaType, string categoryRemoteId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "UPDATE catalog_backfill SET done = 0, nextPage = 2 WHERE sourceId = $sourceId " +
                "AND mediaType = $mediaType AND categoryRemoteId = $categoryRemoteId")
            .Bind("$sourceId", sourceId)
            .Bind("$mediaType", MobileConverters.ToDb(mediaType))
            .Bind("$categoryRemoteId", categoryRemoteId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>How many categories of this phase still owe pages — 0 means the catalogue is whole.</summary>
    public static async Task<int> PendingCountAsync(SqliteConnection connection, long sourceId, MediaType mediaType, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT COUNT(*) FROM catalog_backfill WHERE sourceId = $sourceId AND mediaType = $mediaType AND done = 0")
            .Bind("$sourceId", sourceId)
            .Bind("$mediaType", MobileConverters.ToDb(mediaType));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    /// <summary>
    /// Which of <paramref name="sourceIds"/> still owe pages. Observes only this small table in Room,
    /// so it re-runs on each cursor advance for the price of an indexed lookup.
    /// </summary>
    public static async Task<List<long>> ObserveFillingAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            "SELECT DISTINCT sourceId FROM catalog_backfill WHERE done = 0 " +
            $"AND sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) ORDER BY sourceId";
        await using var command = connection.Command(sql).BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var ids = new List<long>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    /// <summary>Films and series stored so far for <paramref name="sourceIds"/> — two counts on the <c>sourceId</c> index.</summary>
    public static async Task<int> TitlesStoredAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT (SELECT COUNT(*) FROM movies WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})) + " +
            $"(SELECT COUNT(*) FROM series WHERE sourceId IN ({MobileSql.InList("sourceIdsSeries", sourceIds.Count)}))";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .BindList("sourceIdsSeries", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    /// <summary>The phase's reconciliation target: the sum of the portal's own per-category totals.</summary>
    public static async Task<int> AdvertisedTotalAsync(SqliteConnection connection, long sourceId, MediaType mediaType, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT COALESCE(SUM(totalItems), 0) FROM catalog_backfill WHERE sourceId = $sourceId AND mediaType = $mediaType")
            .Bind("$sourceId", sourceId)
            .Bind("$mediaType", MobileConverters.ToDb(mediaType));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    /// <summary>Dropped when a phase is re-planned from scratch, and by the CASCADE when a source is deleted.</summary>
    public static async Task ClearAsync(SqliteConnection connection, long sourceId, MediaType mediaType, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM catalog_backfill WHERE sourceId = $sourceId AND mediaType = $mediaType")
            .Bind("$sourceId", sourceId)
            .Bind("$mediaType", MobileConverters.ToDb(mediaType));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Single read helper shared by the <c>SELECT *</c> queries in this DAO.</summary>
    private static async Task<List<CatalogBackfillEntity>> ReadAllAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<CatalogBackfillEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapCatalogBackfill(reader));
        }

        return rows;
    }
}
