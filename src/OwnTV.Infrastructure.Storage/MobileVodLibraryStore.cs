using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IVodLibraryStore" /> — the coordinated Wave-3 anticipation that keeps
/// Catalog reads and user-data writes on the same database. Favorites and history use the Room
/// <c>favorites</c>/<c>watch_history</c> tables by catalog row id (the same rows
/// <see cref="MobileVodQuery" /> joins for its Favorites/History special categories); hidden,
/// locked categories, string-keyed progress, metadata and settings live in Windows-only tables
/// (<c>windows_vod_*</c>, migration v3) because Room v57 has no equivalent columns — the legacy
/// string item-key semantics are preserved there verbatim.
///
/// Documented difference from the legacy store: favorites/history for a title that no longer
/// exists in the catalog are not listed (Room rows cannot resolve an item key), whereas the legacy
/// store could keep orphan keys. Full Room-native progress/metadata migration remains Wave 3.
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
            SELECT itemKey, positionMs, durationMs, updatedAtMs FROM windows_vod_progress WHERE profileId = $profile;
            """).Bind("$profile", profileId);
        var result = new Dictionary<string, VodProgress>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = reader.GetString(0);
            result[key] = new VodProgress(profileId, key, reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
        }

        return result;
    }

    public async Task<VodProgress?> GetProgressAsync(long profileId, string itemKey, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT positionMs, durationMs, updatedAtMs FROM windows_vod_progress
            WHERE profileId = $profile AND itemKey = $key;
            """).Bind("$profile", profileId).Bind("$key", itemKey);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new VodProgress(profileId, itemKey, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2))
            : null;
    }

    public async Task SaveProgressAsync(VodProgress progress, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        await ExecuteAsync(async (conn, token) =>
        {
            await using var command = conn.Command("""
                INSERT INTO windows_vod_progress (profileId, itemKey, positionMs, durationMs, updatedAtMs)
                VALUES ($profile, $key, $position, $duration, $updated)
                ON CONFLICT (profileId, itemKey) DO UPDATE SET
                    positionMs = excluded.positionMs,
                    durationMs = excluded.durationMs,
                    updatedAtMs = excluded.updatedAtMs;
                """).Bind("$profile", progress.ProfileId)
                .Bind("$key", progress.ItemKey)
                .Bind("$position", Math.Max(0, progress.PositionMs))
                .Bind("$duration", Math.Max(0, progress.DurationMs))
                .Bind("$updated", progress.UpdatedAtMs);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task ClearProgressAsync(long profileId, string itemKey, CancellationToken ct = default)
    {
        await ExecuteAsync(async (conn, token) =>
        {
            await using var command = conn.Command("""
                DELETE FROM windows_vod_progress WHERE profileId = $profile AND itemKey = $key;
                """).Bind("$profile", profileId).Bind("$key", itemKey);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
        await using var command = connection.Command(MetadataSelect + " WHERE itemKey = $key;").Bind("$key", itemKey);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadMetadata(reader) : null;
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
            var parameters = chunk
                .Select((_, index) => "$key" + index.ToString(CultureInfo.InvariantCulture))
                .ToArray();
            await using var command = connection.Command(
                MetadataSelect + $" WHERE itemKey IN ({string.Join(", ", parameters)});");
            for (var index = 0; index < chunk.Length; index++)
            {
                command.Parameters.AddWithValue(parameters[index], chunk[index]);
            }

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var metadata = ReadMetadata(reader);
                result[metadata.ItemKey] = metadata;
            }
        }

        return result;
    }

    public async Task SaveMetadataAsync(VodMetadata metadata, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        await ExecuteAsync(async (conn, token) =>
        {
            await using var command = conn.Command("""
                INSERT INTO windows_vod_metadata (
                    itemKey, tmdbId, titleArtUrl, backdropUrl, overview, genresJson, castJson,
                    trailerKey, rating, year, fetchedAtMs)
                VALUES ($key, $tmdb, $art, $backdrop, $overview, $genres, $cast, $trailer, $rating, $year, $fetched)
                ON CONFLICT (itemKey) DO UPDATE SET
                    tmdbId = excluded.tmdbId, titleArtUrl = excluded.titleArtUrl,
                    backdropUrl = excluded.backdropUrl, overview = excluded.overview,
                    genresJson = excluded.genresJson, castJson = excluded.castJson,
                    trailerKey = excluded.trailerKey, rating = excluded.rating,
                    year = excluded.year, fetchedAtMs = excluded.fetchedAtMs;
                """).Bind("$key", metadata.ItemKey)
                .Bind("$tmdb", metadata.TmdbId)
                .Bind("$art", metadata.TitleArtUrl)
                .Bind("$backdrop", metadata.BackdropUrl)
                .Bind("$overview", metadata.Overview)
                .Bind("$genres", metadata.GenresJson)
                .Bind("$cast", metadata.CastJson)
                .Bind("$trailer", metadata.TrailerKey)
                .Bind("$rating", metadata.Rating)
                .Bind("$year", metadata.Year)
                .Bind("$fetched", metadata.FetchedAtMs);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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

    private const string MetadataSelect = """
        SELECT itemKey, tmdbId, titleArtUrl, backdropUrl, overview, genresJson, castJson,
               trailerKey, rating, year, fetchedAtMs
        FROM windows_vod_metadata
        """;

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

    private static VodMetadata ReadMetadata(SqliteDataReader reader) => new(
        reader.GetString(0),
        NullableString(reader, 1),
        NullableString(reader, 2),
        NullableString(reader, 3),
        NullableString(reader, 4),
        NullableString(reader, 5),
        NullableString(reader, 6),
        NullableString(reader, 7),
        reader.IsDBNull(8) ? null : reader.GetDouble(8),
        reader.IsDBNull(9) ? null : reader.GetInt32(9),
        reader.GetInt64(10));

    private static string? NullableString(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetString(index);
}
