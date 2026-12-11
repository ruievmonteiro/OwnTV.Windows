using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IVodLibraryStore" />. Favorites/history use Room
/// <c>favorites</c>/<c>watch_history</c> by catalog row id (the same rows
/// <see cref="MobileVodQuery" /> joins); progress uses Room <c>playback_progress</c> and metadata
/// uses Room <c>metadata_cache</c>/<c>metadata_match</c> (Wave 3 Room-native migration — the
/// interim <c>windows_vod_progress</c>/<c>windows_vod_metadata</c> tables from migration v3 are
/// superseded and no longer read/written). Hidden, locked categories and settings live in
/// Windows-only tables (<c>windows_vod_hidden</c>/<c>windows_vod_locked_categories</c>/
/// <c>windows_meta</c>) because Room v57 has no equivalent columns.
///
/// Documented differences from the legacy store: rows whose catalog item was deleted are not
/// listed (purge orphans cleans them); progress/metadata for unresolvable item keys are dropped
/// on write (Room rows are id-based); a non-numeric TMDB id is stored as 0. Item keys keep the
/// legacy <c>"sourceId:nativeId"</c> and episode <c>"sourceId:seriesNative:episodeNative"</c>
/// formats and are resolved to catalog rows on every operation.
/// </summary>
public sealed class MobileVodLibraryStore(MobileDatabase database) : IVodLibraryStore
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<IReadOnlySet<string>> ListFavoritesAsync(long profileId, VodKind kind, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var table = kind == VodKind.Movie ? "movies" : "series";
        var mediaType = kind == VodKind.Movie ? "MOVIE" : "SERIES";
        await using var command = connection.Command($"""
            SELECT t.sourceId, t.remoteId FROM favorites f
            JOIN {table} t ON t.id = f.itemId
            WHERE f.profileId = $profile AND f.mediaType = '{mediaType}';
            """).Bind("$profile", profileId);
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(reader.GetInt64(0).ToString(CultureInfo.InvariantCulture) + ":" + reader.GetString(1));
        }

        return result;
    }

    public async Task SetFavoriteAsync(
        long profileId,
        VodKind kind,
        string itemKey,
        bool favorite,
        CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var itemId = await ResolveItemIdAsync(conn, kind, itemKey, token).ConfigureAwait(false);
            if (itemId is null)
            {
                return; // unknown/deleted title: Room favorites are row-id based (see class summary)
            }

            var mediaType = kind == VodKind.Movie ? "MOVIE" : "SERIES";
            if (favorite)
            {
                await using var insert = conn.Command("""
                    INSERT OR IGNORE INTO favorites (profileId, mediaType, itemId, addedAt)
                    VALUES ($profile, $type, $item, $now);
                    """).Bind("$profile", profileId).Bind("$type", mediaType).Bind("$item", itemId.Value)
                    .Bind("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            else
            {
                await using var delete = conn.Command("""
                    DELETE FROM favorites WHERE profileId = $profile AND mediaType = $type AND itemId = $item;
                    """).Bind("$profile", profileId).Bind("$type", mediaType).Bind("$item", itemId.Value);
                await delete.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlySet<string>> ListHiddenAsync(long profileId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT itemKey FROM windows_vod_hidden WHERE profileId = $profile;
            """).Bind("$profile", profileId);
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    public async Task SetHiddenAsync(long profileId, string itemKey, bool hidden, CancellationToken ct = default)
    {
        await ExecuteAsync(async (conn, token) =>
        {
            await using var command = conn.Command(hidden
                ? "INSERT OR IGNORE INTO windows_vod_hidden (profileId, itemKey) VALUES ($profile, $key);"
                : "DELETE FROM windows_vod_hidden WHERE profileId = $profile AND itemKey = $key;")
                .Bind("$profile", profileId).Bind("$key", itemKey);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, VodProgress>> ListProgressAsync(long profileId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT p.mediaType, p.positionMs, p.durationMs, p.updatedAt,
                   m.sourceId, m.remoteId, s.sourceId, s.remoteId,
                   es.sourceId, es.remoteId, COALESCE(e.remoteId, 's' || e.seasonNumber || 'e' || e.episodeNumber)
            FROM playback_progress p
            LEFT JOIN movies m ON p.mediaType = 'MOVIE' AND m.id = p.itemId
            LEFT JOIN series s ON p.mediaType = 'SERIES' AND s.id = p.itemId
            LEFT JOIN episodes e ON p.mediaType = 'EPISODE' AND e.id = p.itemId
            LEFT JOIN series es ON es.id = e.seriesId
            WHERE p.profileId = $profile;
            """).Bind("$profile", profileId);
        var result = new Dictionary<string, VodProgress>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = reader.GetString(0) switch
            {
                "MOVIE" => reader.IsDBNull(4) ? null : reader.GetInt64(4).ToString(CultureInfo.InvariantCulture) + ":" + reader.GetString(5),
                "SERIES" => reader.IsDBNull(6) ? null : reader.GetInt64(6).ToString(CultureInfo.InvariantCulture) + ":" + reader.GetString(7),
                "EPISODE" => reader.IsDBNull(8) ? null : reader.GetInt64(8).ToString(CultureInfo.InvariantCulture) + ":" + reader.GetString(9) + ":" + reader.GetString(10),
                _ => null,
            };
            if (key is null)
            {
                continue; // orphan row (catalog item deleted); PurgeOrphans removes it
            }

            result[key] = new VodProgress(profileId, key, reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
        }

        return result;
    }

    public async Task<VodProgress?> GetProgressAsync(long profileId, string itemKey, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var target = await ResolveProgressTargetAsync(connection, itemKey, ct).ConfigureAwait(false);
        if (target is null)
        {
            return null;
        }

        var row = await ProgressDao.GetAsync(connection, profileId, target.Value.Type, target.Value.ItemId, ct)
            .ConfigureAwait(false);
        return row is null
            ? null
            : new VodProgress(profileId, itemKey, row.PositionMs, row.DurationMs, row.UpdatedAt);
    }

    public async Task SaveProgressAsync(VodProgress progress, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        await ExecuteAsync(async (conn, token) =>
        {
            var target = await ResolveProgressTargetAsync(conn, progress.ItemKey, token).ConfigureAwait(false);
            if (target is null)
            {
                return; // unresolvable key: Room progress is row-id based (see class summary)
            }

            await ProgressDao.SaveAsync(conn, new PlaybackProgressEntity
            {
                ProfileId = progress.ProfileId,
                MediaType = target.Value.Type,
                ItemId = target.Value.ItemId,
                PositionMs = Math.Max(0, progress.PositionMs),
                DurationMs = Math.Max(0, progress.DurationMs),
                UpdatedAt = progress.UpdatedAtMs,
            }, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task ClearProgressAsync(long profileId, string itemKey, CancellationToken ct = default)
    {
        await ExecuteAsync(async (conn, token) =>
        {
            var target = await ResolveProgressTargetAsync(conn, itemKey, token).ConfigureAwait(false);
            if (target is null)
            {
                return;
            }

            await ProgressDao.ClearAsync(conn, profileId, target.Value.Type, target.Value.ItemId, token)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListHistoryAsync(
        long profileId,
        VodKind kind,
        int limit,
        CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var table = kind == VodKind.Movie ? "movies" : "series";
        var mediaType = kind == VodKind.Movie ? "MOVIE" : "SERIES";
        await using var command = connection.Command($"""
            SELECT t.sourceId, t.remoteId FROM watch_history h
            JOIN {table} t ON t.id = h.itemId
            WHERE h.profileId = $profile AND h.mediaType = '{mediaType}'
            ORDER BY h.watchedAt DESC LIMIT $limit;
            """).Bind("$profile", profileId).Bind("$limit", Math.Clamp(limit, 1, 500));
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(reader.GetInt64(0).ToString(CultureInfo.InvariantCulture) + ":" + reader.GetString(1));
        }

        return result;
    }

    public async Task RecordHistoryAsync(long profileId, VodKind kind, string itemKey, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var itemId = await ResolveItemIdAsync(conn, kind, itemKey, token).ConfigureAwait(false);
            if (itemId is null)
            {
                return;
            }

            var mediaType = kind == VodKind.Movie ? "MOVIE" : "SERIES";
            await using var command = conn.Command("""
                INSERT INTO watch_history (profileId, mediaType, itemId, watchedAt)
                VALUES ($profile, $type, $item, $now)
                ON CONFLICT(profileId, mediaType, itemId) DO UPDATE SET watchedAt = excluded.watchedAt;
                """).Bind("$profile", profileId).Bind("$type", mediaType).Bind("$item", itemId.Value)
                .Bind("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task RemoveHistoryAsync(long profileId, string itemKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemKey);
        if (!VodKey.TryParse(itemKey, out var key))
        {
            return;
        }

        await ExecuteAsync(async (conn, token) =>
        {
            foreach (var kind in new[] { VodKind.Movie, VodKind.Series })
            {
                var itemId = await ResolveItemIdAsync(conn, kind, key, token).ConfigureAwait(false);
                if (itemId is null)
                {
                    continue;
                }

                var mediaType = kind == VodKind.Movie ? "MOVIE" : "SERIES";
                await using var delete = conn.Command("""
                    DELETE FROM watch_history WHERE profileId = $profile AND mediaType = $type AND itemId = $item;
                    """).Bind("$profile", profileId).Bind("$type", mediaType).Bind("$item", itemId.Value);
                await delete.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task ClearHistoryAsync(long profileId, VodKind kind, CancellationToken ct = default)
    {
        await ExecuteAsync(async (conn, token) =>
        {
            var mediaType = kind == VodKind.Movie ? "MOVIE" : "SERIES";
            await using var command = conn.Command("""
                DELETE FROM watch_history WHERE profileId = $profile AND mediaType = $type;
                """).Bind("$profile", profileId).Bind("$type", mediaType);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<VodMetadata?> GetMetadataAsync(string itemKey, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var entity = await MetadataDao.GetCacheAsync(connection, itemKey, ct).ConfigureAwait(false);
        return entity is null ? null : ToMetadata(entity);
    }

    public async Task<IReadOnlyDictionary<string, VodMetadata>> ListMetadataAsync(
        IReadOnlyCollection<string> itemKeys,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, VodMetadata>(StringComparer.Ordinal);
        var keys = itemKeys.Distinct(StringComparer.Ordinal).ToArray();
        foreach (var chunk in keys.Chunk(400))
        {
            await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
            foreach (var key in chunk)
            {
                var entity = await MetadataDao.GetCacheAsync(connection, key, ct).ConfigureAwait(false);
                if (entity is not null)
                {
                    var metadata = ToMetadata(entity);
                    result[metadata.ItemKey] = metadata;
                }
            }
        }

        return result;
    }

    public async Task SaveMetadataAsync(VodMetadata metadata, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        await ExecuteAsync(async (conn, token) =>
        {
            var type = MetadataTypeOf(metadata.ItemKey);
            var tmdbId = int.TryParse(metadata.TmdbId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0;
            // Room requires a title (display field; never used for matching/search — those key on
            // Key/TmdbId). The port record carries no title, so resolve the catalog title and fall
            // back to the item key only when the title row no longer exists.
            var catalogTitle = await ResolveCatalogTitleAsync(conn, metadata.ItemKey, type, token).ConfigureAwait(false);
            await MetadataDao.UpsertCacheAsync(conn, new MetadataCacheEntity
            {
                Key = metadata.ItemKey,
                TmdbId = tmdbId,
                Type = MobileConverters.ToDb(type),
                Title = catalogTitle ?? metadata.ItemKey,
                Year = metadata.Year,
                Overview = metadata.Overview,
                PosterPath = metadata.TitleArtUrl,
                BackdropPath = metadata.BackdropUrl,
                Rating = metadata.Rating,
                GenresJson = metadata.GenresJson,
                CastJson = metadata.CastJson,
                TrailerKey = metadata.TrailerKey,
                LogoPath = metadata.LogoUrl,
                UpdatedAt = metadata.FetchedAtMs,
            }, token).ConfigureAwait(false);
            await MetadataDao.UpsertMatchAsync(conn, new MetadataMatchEntity
            {
                LocalKey = metadata.ItemKey,
                Type = MobileConverters.ToDb(type),
                TmdbId = tmdbId > 0 ? tmdbId : null,
                Confidence = 1.0,
                UpdatedAt = metadata.FetchedAtMs,
            }, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlySet<string>> ListLockedCategoriesAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT categoryName FROM windows_vod_locked_categories WHERE locked = 1;
            """);
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    public async Task SetCategoryLockedAsync(string category, bool locked, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        await ExecuteAsync(async (conn, token) =>
        {
            await using var command = conn.Command(locked
                ? "INSERT OR REPLACE INTO windows_vod_locked_categories (categoryName, locked) VALUES ($category, 1);"
                : "DELETE FROM windows_vod_locked_categories WHERE categoryName = $category;")
                .Bind("$category", category);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT `value` FROM windows_meta WHERE `key` = $key;
            """).Bind("$key", "vod." + key);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var text = value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(text) ? null : text;
    }

    public async Task SetSettingAsync(string key, string? value, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await ExecuteAsync(async (conn, token) =>
        {
            await using var command = conn.Command("""
                INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
                ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
                """).Bind("$key", "vod." + key).Bind("$value", value ?? string.Empty);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves a legacy item key to a Room progress target: episode composite keys
    /// ("sourceId:seriesNative:episodeNative") first, then series, then movie.
    /// </summary>
    private static async Task<(MediaType Type, long ItemId)?> ResolveProgressTargetAsync(
        SqliteConnection connection,
        string itemKey,
        CancellationToken ct)
    {
        if (!VodKey.TryParse(itemKey, out var key))
        {
            return null;
        }

        await using (var episode = connection.Command("""
            SELECT e.id FROM episodes e
            JOIN series s ON s.id = e.seriesId
            WHERE s.sourceId = $source
              AND $native = s.remoteId || ':' || COALESCE(e.remoteId, 's' || e.seasonNumber || 'e' || e.episodeNumber)
            LIMIT 1;
            """).Bind("$source", key.SourceId).Bind("$native", key.NativeId))
        {
            var value = await episode.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (value is not null and not DBNull)
            {
                return (MediaType.Episode, Convert.ToInt64(value, CultureInfo.InvariantCulture));
            }
        }

        var seriesId = await ResolveItemIdAsync(connection, VodKind.Series, key, ct).ConfigureAwait(false);
        if (seriesId is not null)
        {
            return (MediaType.Series, seriesId.Value);
        }

        var movieId = await ResolveItemIdAsync(connection, VodKind.Movie, key, ct).ConfigureAwait(false);
        return movieId is null ? null : (MediaType.Movie, movieId.Value);
    }

    private static MediaType MetadataTypeOf(string itemKey) =>
        VodKey.TryParse(itemKey, out var key) &&
        (key.NativeId.StartsWith("series:", StringComparison.Ordinal) ||
         key.NativeId.StartsWith("s:", StringComparison.Ordinal))
            ? MediaType.Series
            : MediaType.Movie;

    private static async Task<string?> ResolveCatalogTitleAsync(
        SqliteConnection connection,
        string itemKey,
        MediaType type,
        CancellationToken ct)
    {
        if (!VodKey.TryParse(itemKey, out var key))
        {
            return null;
        }

        var table = type == MediaType.Series ? "series" : "movies";
        await using var command = connection.Command($"""
            SELECT name FROM {table} WHERE sourceId = $source AND remoteId = $native LIMIT 1;
            """).Bind("$source", key.SourceId).Bind("$native", key.NativeId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static VodMetadata ToMetadata(MetadataCacheEntity entity) => new(
        entity.Key,
        entity.TmdbId.ToString(CultureInfo.InvariantCulture),
        entity.PosterPath,
        entity.BackdropPath,
        entity.Overview,
        entity.GenresJson,
        entity.CastJson,
        entity.TrailerKey,
        entity.Rating,
        entity.Year,
        entity.UpdatedAt,
        LogoUrl: entity.LogoPath);

    private async Task ExecuteAsync(Func<SqliteConnection, CancellationToken, Task> body, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, body, ct).ConfigureAwait(false);
    }

    private static async Task<long?> ResolveItemIdAsync(
        SqliteConnection connection,
        VodKind kind,
        string itemKey,
        CancellationToken ct)
    {
        if (!VodKey.TryParse(itemKey, out var key))
        {
            return null;
        }

        return await ResolveItemIdAsync(connection, kind, key, ct).ConfigureAwait(false);
    }

    private static async Task<long?> ResolveItemIdAsync(
        SqliteConnection connection,
        VodKind kind,
        VodKey key,
        CancellationToken ct)
    {
        var table = kind == VodKind.Movie ? "movies" : "series";
        await using var command = connection.Command($"""
            SELECT id FROM {table} WHERE sourceId = $source AND remoteId = $native LIMIT 1;
            """).Bind("$source", key.SourceId).Bind("$native", key.NativeId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

}
