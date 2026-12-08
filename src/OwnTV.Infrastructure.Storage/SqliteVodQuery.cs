using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using OwnTV.Core;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Reads movies, series and episodes from the VOD tables added in migration 9.</summary>
public sealed class SqliteVodQuery(StorageDatabase database) : IVodQuery
{
    private readonly StorageDatabase _database = database;

    public async Task<IReadOnlyList<VodCategoryInfo>> ListCategoriesAsync(
        VodKind kind, bool kidsOnly = false, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var excluded = await VodCategoryVisibility.ExcludedNamesAsync(connection, kidsOnly, ct).ConfigureAwait(false);
        var excludedBindings = new List<(string Name, object Value)>();
        var exclusion = VodCategoryVisibility.BuildClause(excluded, excludedBindings);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.category_name, t.provider_name, COUNT(*),
                   COALESCE(l.locked, 0)
            FROM vod_titles t
            LEFT JOIN vod_locked_categories l ON l.category_name = t.category_name
            JOIN sources src ON src.id = t.source_id
            WHERE t.kind = $kind
              AND CASE WHEN t.kind = 0 THEN src.sync_movies ELSE src.sync_series END = 1
            """;
        if (exclusion.Length > 0)
        {
            command.CommandText += "\n  AND " + exclusion;
        }

        command.CommandText += "\n" + """
            GROUP BY t.category_name, t.provider_name, l.locked
            ORDER BY t.provider_name COLLATE NOCASE, t.category_name COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$kind", (int)kind);
        AddParameters(command, excludedBindings);

        var result = new List<VodCategoryInfo>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new VodCategoryInfo(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetInt32(3) != 0));
        }

        return result;
    }

    public async Task<IReadOnlyList<VodTitle>> ListAsync(VodFilter filter, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var excluded = await VodCategoryVisibility.ExcludedNamesAsync(connection, filter.KidsOnly, ct).ConfigureAwait(false);
        var (sql, bindings) = BuildListSql(filter, includePaging: true, excluded);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        AddParameters(command, bindings);

        var result = new List<VodTitle>(Math.Clamp(filter.Limit, 1, 1000));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(ReadTitle(reader));
        }

        return result;
    }

    public async Task<int> CountAsync(
        VodKind kind, string category, string search, bool kidsOnly = false, CancellationToken ct = default)
    {
        var filter = new VodFilter(kind, category ?? string.Empty, search ?? string.Empty, KidsOnly: kidsOnly);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var excluded = await VodCategoryVisibility.ExcludedNamesAsync(connection, kidsOnly, ct).ConfigureAwait(false);
        var (sql, bindings) = BuildListSql(filter, includePaging: false, excluded, includeOrder: false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM (" + sql + ");";
        AddParameters(command, bindings);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Preview counter for the settings regex editor: reads every category, including filtered ones,
    /// and applies the pattern in memory. Invalid or empty patterns count everything.
    /// </summary>
    public async Task<VodFilterCounts> CountMatchingCategoriesAsync(
        string? pattern,
        CancellationToken ct = default)
    {
        var regex = CategoryNameFilter.Compile(pattern);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT category_name, COUNT(*) FROM vod_titles GROUP BY category_name;";

        var categories = 0;
        var titles = 0;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            if (regex is not null && !CategoryNameFilter.IsMatch(name, regex))
            {
                continue;
            }

            categories++;
            titles += reader.GetInt32(1);
        }

        return new VodFilterCounts(categories, titles);
    }

    public async Task<VodTitle?> GetAsync(VodKey key, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectColumns + " WHERE t.source_id = $source AND t.native_id = $native LIMIT 1;";
        command.Parameters.AddWithValue("$source", key.SourceId);
        command.Parameters.AddWithValue("$native", key.NativeId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadTitle(reader) : null;
    }

    public async Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(VodKey seriesKey, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT native_id, season_number, episode_number, name, stream_url, still_url, plot,
                   duration_secs, air_date
            FROM vod_episodes
            WHERE source_id = $source AND series_native_id = $series
            ORDER BY season_number, episode_number, name COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$source", seriesKey.SourceId);
        command.Parameters.AddWithValue("$series", seriesKey.NativeId);

        var episodes = new List<VodEpisode>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            episodes.Add(new VodEpisode(
                reader.GetString(0),
                seriesKey,
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetInt32(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return episodes;
    }

    public async Task<long> GetEpisodesSyncedAtAsync(VodKey seriesKey, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT episodes_synced_at
            FROM vod_titles
            WHERE source_id = $source AND native_id = $native AND kind = $kind
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$source", seriesKey.SourceId);
        command.Parameters.AddWithValue("$native", seriesKey.NativeId);
        command.Parameters.AddWithValue("$kind", (int)VodKind.Series);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<VodEpisode?> GetEpisodeAsync(string nativeId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT native_id, source_id, series_native_id, season_number, episode_number, name, stream_url,
                   still_url, plot, duration_secs, air_date
            FROM vod_episodes WHERE native_id = $native LIMIT 1;
            """;
        command.Parameters.AddWithValue("$native", nativeId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new VodEpisode(
            reader.GetString(0),
            new VodKey(reader.GetInt64(1), reader.GetString(2)),
            reader.GetInt32(3),
            reader.GetInt32(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetInt32(9),
            reader.IsDBNull(10) ? null : reader.GetString(10));
    }

    private const string SelectColumns = """
        SELECT t.source_id, t.native_id, t.kind, t.name, t.category_name, t.stream_url, t.poster_url,
               t.backdrop_url, t.year, t.rating, t.duration_secs, t.plot, t.genres_json, t.added_at_ms,
               t.provider_name
        FROM vod_titles t
        """;

    private static (string Sql, List<(string Name, object Value)> Bindings) BuildListSql(
        VodFilter filter,
        bool includePaging,
        IReadOnlySet<string> excluded,
        bool includeOrder = true)
    {
        var sql = new StringBuilder(SelectColumns);
        var bindings = new List<(string, object)>();
        var where = new List<string>
        {
            "t.kind = $kind",
            "EXISTS (SELECT 1 FROM sources src WHERE src.id = t.source_id AND CASE WHEN t.kind = 0 THEN src.sync_movies ELSE src.sync_series END = 1)",
        };
        bindings.Add(("$kind", (int)filter.Kind));

        if (!string.IsNullOrEmpty(filter.Category) && !VodCategoryKeys.IsSpecial(filter.Category))
        {
            where.Add("t.category_name = $category");
            bindings.Add(("$category", filter.Category));
        }

        var folded = TextSearch.Fold(filter.Search);
        if (folded.Length > 0)
        {
            where.Add("t.name_search LIKE $search");
            bindings.Add(("$search", "%" + folded.Replace('%', ' ').Replace('_', ' ') + "%"));
        }

        if (string.Equals(filter.Category, VodCategoryKeys.Favorites, StringComparison.Ordinal))
        {
            sql.Append(" INNER JOIN vod_favorites f ON f.item_key = t.source_id || ':' || t.native_id AND f.profile_id = $profile");
            bindings.Add(("$profile", filter.ProfileId));
        }
        else if (string.Equals(filter.Category, VodCategoryKeys.History, StringComparison.Ordinal))
        {
            sql.Append(" INNER JOIN vod_history h ON h.item_key = t.source_id || ':' || t.native_id AND h.profile_id = $profile");
            bindings.Add(("$profile", filter.ProfileId));
        }

        // Hidden titles are per profile.
        where.Add("NOT EXISTS (SELECT 1 FROM vod_hidden x WHERE x.profile_id = $hiddenProfile AND x.item_key = t.source_id || ':' || t.native_id)");
        bindings.Add(("$hiddenProfile", filter.ProfileId));

        // Locked categories stay hidden until the PIN gate unlocks them for this session.
        const string LockedCheck = "COALESCE((SELECT locked FROM vod_locked_categories l WHERE l.category_name = t.category_name), 0) = 0";
        if (filter.UnlockedCategories is { Count: > 0 })
        {
            var unlocked = filter.UnlockedCategories.ToArray();
            var terms = new List<string>();
            for (var i = 0; i < unlocked.Length; i++)
            {
                terms.Add($"t.category_name = $unlocked{i}");
                bindings.Add(($"unlocked{i}", unlocked[i]));
            }

            where.Add("(" + LockedCheck + " OR " + string.Join(" OR ", terms) + ")");
        }
        else
        {
            where.Add(LockedCheck);
        }

        var exclusion = VodCategoryVisibility.BuildClause(excluded, bindings);
        if (exclusion.Length > 0)
        {
            where.Add(exclusion);
        }

        sql.Append(" WHERE ").Append(string.Join(" AND ", where));

        var order = filter.Sort switch
        {
            VodSort.Name => "t.name_search, t.source_id, t.native_id",
            VodSort.Rating => "COALESCE(t.rating, 0) DESC, t.name_search",
            VodSort.Added => "t.added_at_ms DESC, t.name_search",
            _ => "t.sort_key, t.source_id, t.native_id"
        };
        if (includeOrder)
        {
            sql.Append(" ORDER BY ").Append(order);
        }

        if (includePaging)
        {
            sql.Append(" LIMIT $limit OFFSET $offset;");
            bindings.Add(("$limit", Math.Clamp(filter.Limit, 1, 1000)));
            bindings.Add(("$offset", Math.Max(0, filter.Offset)));
        }

        // CountAsync wraps this SQL in a subquery, so no trailing semicolon here.
        return (sql.ToString(), bindings);
    }

    private static void AddParameters(SqliteCommand command, List<(string Name, object Value)> bindings)
    {
        foreach (var (name, value) in bindings)
        {
            command.Parameters.AddWithValue(name, value);
        }
    }

    private static VodTitle ReadTitle(SqliteDataReader reader) => new(
        new VodKey(reader.GetInt64(0), reader.GetString(1)),
        (VodKind)reader.GetInt32(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetInt32(8),
        reader.IsDBNull(9) ? null : reader.GetDouble(9),
        reader.IsDBNull(10) ? null : reader.GetInt32(10),
        reader.IsDBNull(11) ? null : reader.GetString(11),
        reader.IsDBNull(12) ? null : reader.GetString(12),
        reader.GetInt64(13),
        reader.GetString(14));
}
