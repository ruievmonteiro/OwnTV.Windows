using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>MetadataDao</c>: the TMDB enrichment cache. Both tables are pure caches, so every method
/// here is a plain snapshot read or write — no Room <c>Flow</c> observers exist in the original.
/// </summary>
public static class MetadataDao
{
    private const string MatchColumns = "`localKey`, `type`, `tmdbId`, `confidence`, `updatedAt`";

    private const string CacheColumns =
        "`key`, `tmdbId`, `imdbId`, `type`, `title`, `year`, `overview`, `posterPath`, `backdropPath`, " +
        "`rating`, `genresJson`, `castJson`, `trailerKey`, `logoPath`, `updatedAt`, `airDate`, `originalLanguage`";

    public static async Task<MetadataMatchEntity?> GetMatchAsync(SqliteConnection connection, string localKey, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM metadata_match WHERE localKey = $localKey LIMIT 1")
            .Bind("$localKey", localKey);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapMetadataMatch(reader) : null;
    }

    public static async Task<List<MetadataMatchEntity>> GetMatchesAsync(
        SqliteConnection connection,
        IReadOnlyList<string> keys,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        await using var command = connection
            .Command($"SELECT * FROM metadata_match WHERE localKey IN ({MobileSql.InList("keys", keys.Count)})")
            .BindList("keys", keys);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<MetadataMatchEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapMetadataMatch(reader));
        }

        return rows;
    }

    public static async Task<long> UpsertMatchAsync(
        SqliteConnection connection,
        MetadataMatchEntity match,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(match);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO metadata_match ({MatchColumns}) VALUES ($localKey, $type, $tmdbId, $confidence, $updatedAt)")
            .Bind("$localKey", match.LocalKey)
            .Bind("$type", match.Type)
            .Bind("$tmdbId", match.TmdbId)
            .Bind("$confidence", match.Confidence)
            .Bind("$updatedAt", match.UpdatedAt);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task DeleteMatchAsync(SqliteConnection connection, string localKey, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM metadata_match WHERE localKey = $localKey")
            .Bind("$localKey", localKey);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<MetadataCacheEntity?> GetCacheAsync(SqliteConnection connection, string key, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM metadata_cache WHERE key = $key LIMIT 1")
            .Bind("$key", key);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapMetadataCache(reader) : null;
    }

    public static async Task<List<MetadataCacheEntity>> GetCachesAsync(
        SqliteConnection connection,
        IReadOnlyList<string> keys,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        await using var command = connection
            .Command($"SELECT * FROM metadata_cache WHERE key IN ({MobileSql.InList("keys", keys.Count)})")
            .BindList("keys", keys);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<MetadataCacheEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapMetadataCache(reader));
        }

        return rows;
    }

    public static async Task<long> UpsertCacheAsync(
        SqliteConnection connection,
        MetadataCacheEntity entity,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO metadata_cache ({CacheColumns}) VALUES ($key, $tmdbId, $imdbId, $type, $title, $year, $overview, $posterPath, $backdropPath, $rating, $genresJson, $castJson, $trailerKey, $logoPath, $updatedAt, $airDate, $originalLanguage)")
            .Bind("$key", entity.Key)
            .Bind("$tmdbId", entity.TmdbId)
            .Bind("$imdbId", entity.ImdbId)
            .Bind("$type", entity.Type)
            .Bind("$title", entity.Title)
            .Bind("$year", entity.Year)
            .Bind("$overview", entity.Overview)
            .Bind("$posterPath", entity.PosterPath)
            .Bind("$backdropPath", entity.BackdropPath)
            .Bind("$rating", entity.Rating)
            .Bind("$genresJson", entity.GenresJson)
            .Bind("$castJson", entity.CastJson)
            .Bind("$trailerKey", entity.TrailerKey)
            .Bind("$logoPath", entity.LogoPath)
            .Bind("$updatedAt", entity.UpdatedAt)
            .Bind("$airDate", entity.AirDate)
            .Bind("$originalLanguage", entity.OriginalLanguage);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task<List<long>> UpsertCachesAsync(
        SqliteConnection connection,
        IReadOnlyList<MetadataCacheEntity> entities,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entities);
        var ids = new List<long>(entities.Count);
        foreach (var entity in entities)
        {
            ids.Add(await UpsertCacheAsync(connection, entity, ct).ConfigureAwait(false));
        }

        return ids;
    }

    public static async Task DeleteCacheAsync(SqliteConnection connection, string key, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM metadata_cache WHERE key = $key")
            .Bind("$key", key);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task ClearCacheAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("DELETE FROM metadata_cache");
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task ClearNegativeMatchesAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("DELETE FROM metadata_match WHERE tmdbId IS NULL");
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<int> EvictCacheOlderThanAsync(SqliteConnection connection, long cutoff, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM metadata_cache WHERE updatedAt < $cutoff")
            .Bind("$cutoff", cutoff);
        return await command.ExecuteCountAsync(ct).ConfigureAwait(false);
    }

    public static async Task<int> EvictMatchesOlderThanAsync(SqliteConnection connection, long cutoff, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM metadata_match WHERE updatedAt < $cutoff")
            .Bind("$cutoff", cutoff);
        return await command.ExecuteCountAsync(ct).ConfigureAwait(false);
    }
}
