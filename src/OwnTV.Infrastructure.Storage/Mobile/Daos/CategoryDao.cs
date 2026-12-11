using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>CategoryDao</c>. Flow-returning Room methods are snapshot reads here: WPF has no Room
/// <c>Flow</c>, so observing is a consumer concern and the SQL/projection stays identical.
/// </summary>
public static class CategoryDao
{
    private const string Columns = "`id`, `sourceId`, `mediaType`, `name`, `remoteId`, `sortOrder`";

    private const string Values = "$id, $sourceId, $mediaType, $name, $remoteId, $sortOrder";

    /// <summary>Room <c>upsertAll</c>: REPLACE, returning the rowid of every row it wrote.</summary>
    public static async Task<List<long>> UpsertAllAsync(SqliteConnection connection, IReadOnlyList<CategoryEntity> categories, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(categories);
        var rowIds = new List<long>(categories.Count);
        foreach (var category in categories)
        {
            ArgumentNullException.ThrowIfNull(category);
            await using var command = connection
                .Command($"INSERT OR REPLACE INTO categories ({Columns}) VALUES ({Values})")
                .Bind("$id", category.Id == 0 ? null : category.Id)
                .Bind("$sourceId", category.SourceId)
                .Bind("$mediaType", MobileConverters.ToDb(category.MediaType))
                .Bind("$name", category.Name)
                .Bind("$remoteId", category.RemoteId)
                .Bind("$sortOrder", category.SortOrder);
            rowIds.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return rowIds;
    }

    /// <summary>Returns rowids (−1 for IGNOREd conflicts) so the sync can learn new category ids without a re-query.</summary>
    public static async Task<List<long>> InsertAllAsync(SqliteConnection connection, IReadOnlyList<CategoryEntity> categories, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(categories);
        var rowIds = new List<long>(categories.Count);
        foreach (var category in categories)
        {
            ArgumentNullException.ThrowIfNull(category);
            await using var command = connection
                .Command($"INSERT OR IGNORE INTO categories ({Columns}) VALUES ({Values})")
                .Bind("$id", category.Id == 0 ? null : category.Id)
                .Bind("$sourceId", category.SourceId)
                .Bind("$mediaType", MobileConverters.ToDb(category.MediaType))
                .Bind("$name", category.Name)
                .Bind("$remoteId", category.RemoteId)
                .Bind("$sortOrder", category.SortOrder);
            rowIds.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return rowIds;
    }

    public static async Task UpdateAllAsync(SqliteConnection connection, IReadOnlyList<CategoryEntity> categories, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(categories);
        foreach (var category in categories)
        {
            ArgumentNullException.ThrowIfNull(category);
            await using var command = connection
                .Command("""
                    UPDATE categories SET `sourceId` = $sourceId, `mediaType` = $mediaType, `name` = $name,
                        `remoteId` = $remoteId, `sortOrder` = $sortOrder
                    WHERE id = $id
                    """)
                .Bind("$sourceId", category.SourceId)
                .Bind("$mediaType", MobileConverters.ToDb(category.MediaType))
                .Bind("$name", category.Name)
                .Bind("$remoteId", category.RemoteId)
                .Bind("$sortOrder", category.SortOrder)
                .Bind("$id", category.Id);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Grouped by provider (source creation order) first, so multi-source lists don't interleave two
    /// providers' categories. Observed through a Flow in Room, read as a snapshot here.
    /// </summary>
    public static async Task<List<CategoryEntity>> ObserveAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        MediaType type,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            "SELECT categories.* FROM categories " +
            "JOIN sources ON sources.id = categories.sourceId " +
            $"WHERE categories.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND categories.mediaType = $type " +
            "ORDER BY sources.createdAt ASC, categories.sortOrder ASC, categories.name ASC";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .Bind("$type", MobileConverters.ToDb(type));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<CategoryEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapCategory(reader));
        }

        return rows;
    }

    public static async Task<CategoryEntity?> GetByIdAsync(SqliteConnection connection, long id, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM categories WHERE id = $id").Bind("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapCategory(reader) : null;
    }

    /// <summary>Room <c>count</c>: a <c>Flow&lt;Int&gt;</c> in Mobile, a snapshot count here.</summary>
    public static async Task<int> CountAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, MediaType type, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT COUNT(*) FROM categories WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND mediaType = $type";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .Bind("$type", MobileConverters.ToDb(type));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    public static async Task ClearAsync(SqliteConnection connection, long sourceId, MediaType type, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM categories WHERE sourceId = $sourceId AND mediaType = $type")
            .Bind("$sourceId", sourceId)
            .Bind("$type", MobileConverters.ToDb(type));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<List<CategoryEntity>> FindByRemoteIdsAsync(
        SqliteConnection connection,
        long sourceId,
        MediaType type,
        IReadOnlyList<string> remoteIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(remoteIds);
        var sql =
            "SELECT * FROM categories WHERE sourceId = $sourceId AND mediaType = $type " +
            $"AND remoteId IN ({MobileSql.InList("remoteIds", remoteIds.Count)})";
        await using var command = connection
            .Command(sql)
            .Bind("$sourceId", sourceId)
            .Bind("$type", MobileConverters.ToDb(type))
            .BindList("remoteIds", remoteIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<CategoryEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapCategory(reader));
        }

        return rows;
    }

    public static async Task<List<string>> RemoteIdsForSourceAsync(SqliteConnection connection, long sourceId, MediaType type, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT remoteId FROM categories WHERE sourceId = $sourceId AND mediaType = $type AND remoteId IS NOT NULL")
            .Bind("$sourceId", sourceId)
            .Bind("$type", MobileConverters.ToDb(type));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var remoteIds = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            remoteIds.Add(reader.GetString(0));
        }

        return remoteIds;
    }

    public static async Task DeleteByRemoteIdsAsync(
        SqliteConnection connection,
        long sourceId,
        MediaType type,
        IReadOnlyList<string> remoteIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(remoteIds);
        var sql =
            "DELETE FROM categories WHERE sourceId = $sourceId AND mediaType = $type " +
            $"AND remoteId IN ({MobileSql.InList("remoteIds", remoteIds.Count)})";
        await using var command = connection
            .Command(sql)
            .Bind("$sourceId", sourceId)
            .Bind("$type", MobileConverters.ToDb(type))
            .BindList("remoteIds", remoteIds);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A source's film categories that hold no film. Returns how many went.</summary>
    public static async Task<int> DeleteEmptyMovieCategoriesAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "DELETE FROM categories WHERE sourceId = $sourceId AND mediaType = 'MOVIE' " +
                "AND NOT EXISTS (SELECT 1 FROM movies WHERE movies.categoryId = categories.id)")
            .Bind("$sourceId", sourceId);
        return await command.ExecuteCountAsync(ct).ConfigureAwait(false);
    }
}
