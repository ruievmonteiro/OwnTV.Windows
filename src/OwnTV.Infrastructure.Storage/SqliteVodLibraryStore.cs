using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Local per-profile library state for Movies and Series. Never synced.</summary>
public sealed class SqliteVodLibraryStore(StorageDatabase database) : IVodLibraryStore
{
    private readonly StorageDatabase _database = database;

    public async Task<IReadOnlySet<string>> ListFavoritesAsync(long profileId, VodKind kind, CancellationToken ct = default) =>
        await ReadKeysAsync(
            "SELECT item_key FROM vod_favorites WHERE profile_id = $profile AND kind = $kind;",
            ("$profile", profileId), ("$kind", (int)kind), ct).ConfigureAwait(false);

    public async Task SetFavoriteAsync(
        long profileId,
        VodKind kind,
        string itemKey,
        bool favorite,
        CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = favorite
            ? """
              INSERT INTO vod_favorites (profile_id, kind, item_key, added_at_ms)
              VALUES ($profile, $kind, $key, $now)
              ON CONFLICT (profile_id, item_key) DO UPDATE SET kind = excluded.kind, added_at_ms = excluded.added_at_ms;
              """
            : "DELETE FROM vod_favorites WHERE profile_id = $profile AND item_key = $key;";
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$kind", (int)kind);
        command.Parameters.AddWithValue("$key", itemKey);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public Task<IReadOnlySet<string>> ListHiddenAsync(long profileId, CancellationToken ct = default) =>
        ReadKeysAsync(
            "SELECT item_key FROM vod_hidden WHERE profile_id = $profile;",
            ("$profile", profileId), null, ct);

    public async Task SetHiddenAsync(long profileId, string itemKey, bool hidden, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = hidden
            ? "INSERT OR REPLACE INTO vod_hidden (profile_id, item_key) VALUES ($profile, $key);"
            : "DELETE FROM vod_hidden WHERE profile_id = $profile AND item_key = $key;";
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$key", itemKey);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, VodProgress>> ListProgressAsync(long profileId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT item_key, position_ms, duration_ms, updated_at_ms
            FROM vod_progress WHERE profile_id = $profile;
            """;
        command.Parameters.AddWithValue("$profile", profileId);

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
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT position_ms, duration_ms, updated_at_ms FROM vod_progress
            WHERE profile_id = $profile AND item_key = $key;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$key", itemKey);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new VodProgress(profileId, itemKey, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2))
            : null;
    }

    public async Task SaveProgressAsync(VodProgress progress, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO vod_progress (profile_id, item_key, position_ms, duration_ms, updated_at_ms)
            VALUES ($profile, $key, $position, $duration, $updated)
            ON CONFLICT (profile_id, item_key) DO UPDATE SET
                position_ms = excluded.position_ms,
                duration_ms = excluded.duration_ms,
                updated_at_ms = excluded.updated_at_ms;
            """;
        command.Parameters.AddWithValue("$profile", progress.ProfileId);
        command.Parameters.AddWithValue("$key", progress.ItemKey);
        command.Parameters.AddWithValue("$position", Math.Max(0, progress.PositionMs));
        command.Parameters.AddWithValue("$duration", Math.Max(0, progress.DurationMs));
        command.Parameters.AddWithValue("$updated", progress.UpdatedAtMs);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task ClearProgressAsync(long profileId, string itemKey, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM vod_progress WHERE profile_id = $profile AND item_key = $key;";
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$key", itemKey);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListHistoryAsync(
        long profileId,
        VodKind kind,
        int limit,
        CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT h.item_key FROM vod_history h
            INNER JOIN vod_titles t ON t.source_id || ':' || t.native_id = h.item_key
            WHERE h.profile_id = $profile AND t.kind = $kind
            ORDER BY h.watched_at_ms DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$kind", (int)kind);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));

        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    public async Task RecordHistoryAsync(long profileId, VodKind kind, string itemKey, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO vod_history (profile_id, kind, item_key, watched_at_ms)
            VALUES ($profile, $kind, $key, $now)
            ON CONFLICT (profile_id, item_key) DO UPDATE SET
                kind = excluded.kind, watched_at_ms = excluded.watched_at_ms;
            """;
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$kind", (int)kind);
        command.Parameters.AddWithValue("$key", itemKey);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task RemoveHistoryAsync(long profileId, string itemKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemKey);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM vod_history WHERE profile_id = $profile AND item_key = $key;";
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$key", itemKey);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task ClearHistoryAsync(long profileId, VodKind kind, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM vod_history WHERE profile_id = $profile AND kind = $kind;";
        command.Parameters.AddWithValue("$profile", profileId);
        command.Parameters.AddWithValue("$kind", (int)kind);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<VodMetadata?> GetMetadataAsync(string itemKey, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT item_key, tmdb_id, title_art_url, backdrop_url, overview, genres_json, cast_json,
                   trailer_key, rating, year, fetched_at_ms
            FROM vod_metadata WHERE item_key = $key;
            """;
        command.Parameters.AddWithValue("$key", itemKey);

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
            await using var command = connection.CreateCommand();
            var parameters = chunk
                .Select((_, index) => "$key" + index.ToString(CultureInfo.InvariantCulture))
                .ToArray();
            command.CommandText = $"""
                SELECT item_key, tmdb_id, title_art_url, backdrop_url, overview, genres_json, cast_json,
                       trailer_key, rating, year, fetched_at_ms
                FROM vod_metadata WHERE item_key IN ({string.Join(", ", parameters)});
                """;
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
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO vod_metadata (
                item_key, tmdb_id, title_art_url, backdrop_url, overview, genres_json, cast_json,
                trailer_key, rating, year, fetched_at_ms)
            VALUES ($key, $tmdb, $art, $backdrop, $overview, $genres, $cast, $trailer, $rating, $year, $fetched)
            ON CONFLICT (item_key) DO UPDATE SET
                tmdb_id = excluded.tmdb_id, title_art_url = excluded.title_art_url,
                backdrop_url = excluded.backdrop_url, overview = excluded.overview,
                genres_json = excluded.genres_json, cast_json = excluded.cast_json,
                trailer_key = excluded.trailer_key, rating = excluded.rating,
                year = excluded.year, fetched_at_ms = excluded.fetched_at_ms;
            """;
        command.Parameters.AddWithValue("$key", metadata.ItemKey);
        command.Parameters.AddWithValue("$tmdb", (object?)metadata.TmdbId ?? DBNull.Value);
        command.Parameters.AddWithValue("$art", (object?)metadata.TitleArtUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$backdrop", (object?)metadata.BackdropUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$overview", (object?)metadata.Overview ?? DBNull.Value);
        command.Parameters.AddWithValue("$genres", (object?)metadata.GenresJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$cast", (object?)metadata.CastJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$trailer", (object?)metadata.TrailerKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$rating", (object?)metadata.Rating ?? DBNull.Value);
        command.Parameters.AddWithValue("$year", (object?)metadata.Year ?? DBNull.Value);
        command.Parameters.AddWithValue("$fetched", metadata.FetchedAtMs);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public Task<IReadOnlySet<string>> ListLockedCategoriesAsync(CancellationToken ct = default) =>
        ReadKeysAsync("SELECT category_name FROM vod_locked_categories WHERE locked = 1;", null, null, ct);

    public async Task SetCategoryLockedAsync(string category, bool locked, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = locked
            ? "INSERT OR REPLACE INTO vod_locked_categories (category_name, locked) VALUES ($category, 1);"
            : "DELETE FROM vod_locked_categories WHERE category_name = $category;";
        command.Parameters.AddWithValue("$category", category);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", "vod." + key);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var text = value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(text) ? null : text;
    }

    public async Task SetSettingAsync(string key, string? value, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", "vod." + key);
        command.Parameters.AddWithValue("$value", value ?? string.Empty);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlySet<string>> ReadKeysAsync(
        string sql,
        (string Name, object Value)? first,
        (string Name, object Value)? second,
        CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (first is { } a)
        {
            command.Parameters.AddWithValue(a.Name, a.Value);
        }

        if (second is { } b)
        {
            command.Parameters.AddWithValue(b.Name, b.Value);
        }

        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    private static VodMetadata ReadMetadata(System.Data.Common.DbDataReader reader) => new(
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

    private static string? NullableString(System.Data.Common.DbDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetString(index);
}
