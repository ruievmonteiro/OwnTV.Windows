using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using OwnTV.Core;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IVodQuery" />. Reproduces the legacy <c>SqliteVodQuery</c> consumer
/// contract on Room <c>movies</c>/<c>series</c>/<c>seasons</c>/<c>episodes</c> + Windows extensions:
/// per-kind sync-scope gating, exact category filter, Provider/Name/Rating/Added ordering,
/// LIMIT/OFFSET paging, regex+kids visibility exclusion by category name, and Favorites/History
/// special categories joined to the Room <c>favorites</c>/<c>watch_history</c> tables by row id.
///
/// Global search (<see cref="VodFilter.GlobalSearch"/>) runs over the trigger-synchronized Room
/// FTS4 tables (<c>movies_fts</c>/<c>series_fts</c>) like Mobile's <c>searchListFts</c>;
/// category-scoped, Favorites and History searches keep the folded <c>nameSearch</c> LIKE
/// substring semantics (Mobile's folder-scoped DAOs do the same).
///
/// Per-profile hidden titles and PIN-locked categories (Windows-only state, migration v3) are
/// applied here exactly like the legacy query; <c>VodLibraryService</c> additionally filters hidden
/// through its store, which now reads the same tables (<see cref="MobileVodLibraryStore" />).
/// Favorites/history writes land in the same Room tables this query joins.
/// </summary>
public sealed class MobileVodQuery(MobileDatabase database) : IVodQuery
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<IReadOnlyList<VodCategoryInfo>> ListCategoriesAsync(
        VodKind kind, bool kidsOnly = false, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var excluded = await MobileVodVisibility.ExcludedNamesAsync(connection, kidsOnly, ct).ConfigureAwait(false);
        var (table, extTable, idColumn, syncColumn, _) = KindTables(kind);

        await using var command = connection.Command("");
        var sql = new StringBuilder($"""
            SELECT COALESCE(cat.name, ''), COALESCE(x.providerName, src.name), COUNT(*), COALESCE(l.locked, 0)
            FROM {table} t
            JOIN sources src ON src.id = t.sourceId
            LEFT JOIN categories cat ON cat.id = t.categoryId
            LEFT JOIN {extTable} x ON x.{idColumn} = t.id
            LEFT JOIN windows_vod_locked_categories l ON l.categoryName = COALESCE(cat.name, '')
            WHERE src.{syncColumn} = 1
            """);
        AppendExclusion(sql, command, excluded, counter: 0);
        sql.Append("\nGROUP BY COALESCE(cat.name, ''), COALESCE(x.providerName, src.name), COALESCE(l.locked, 0)\n" +
                   "ORDER BY COALESCE(x.providerName, src.name) COLLATE NOCASE, COALESCE(cat.name, '') COLLATE NOCASE;");
        command.CommandText = sql.ToString();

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
        var excluded = await MobileVodVisibility.ExcludedNamesAsync(connection, filter.KidsOnly, ct).ConfigureAwait(false);
        var (sql, bindings) = BuildListSql(filter, includePaging: true, excluded);
        await using var command = connection.Command(sql);
        AddParameters(command, bindings);

        var result = new List<VodTitle>(Math.Clamp(filter.Limit, 1, 1000));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(ReadTitle(reader, filter.Kind));
        }

        return result;
    }

    public async Task<int> CountAsync(
        VodKind kind, string category, string search, bool kidsOnly = false, CancellationToken ct = default)
    {
        var filter = new VodFilter(
            kind,
            category ?? string.Empty,
            search ?? string.Empty,
            KidsOnly: kidsOnly,
            GlobalSearch: string.IsNullOrEmpty(category));
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var excluded = await MobileVodVisibility.ExcludedNamesAsync(connection, kidsOnly, ct).ConfigureAwait(false);
        var (sql, bindings) = BuildListSql(filter, includePaging: false, excluded, includeOrder: false);
        await using var command = connection.Command("SELECT COUNT(*) FROM (" + sql + ");");
        AddParameters(command, bindings);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    public async Task<VodFilterCounts> CountMatchingCategoriesAsync(
        string? pattern,
        CancellationToken ct = default)
    {
        var regex = CategoryNameFilter.Compile(pattern);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT name, SUM(cnt) FROM (
                SELECT COALESCE(cat.name, '') AS name, COUNT(*) AS cnt FROM movies t
                  LEFT JOIN categories cat ON cat.id = t.categoryId GROUP BY COALESCE(cat.name, '')
                UNION ALL
                SELECT COALESCE(cat.name, ''), COUNT(*) FROM series t
                  LEFT JOIN categories cat ON cat.id = t.categoryId GROUP BY COALESCE(cat.name, '')
            ) GROUP BY name;
            """);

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
        foreach (var kind in new[] { VodKind.Movie, VodKind.Series })
        {
            var (sql, bindings) = BuildGetSql(key, kind);
            await using var command = connection.Command(sql);
            AddParameters(command, bindings);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return ReadTitle(reader, kind);
            }
        }

        return null;
    }

    public async Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(VodKey seriesKey, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT COALESCE(e.remoteId, 's' || e.seasonNumber || 'e' || e.episodeNumber),
                   e.seasonNumber, e.episodeNumber, e.name, e.streamUrl, e.imageUrl, e.plot,
                   e.durationSecs, e.airDateMs, x.airDateOriginal, e.containerExt, e.httpHeaders,
                   e.drmConfig, e.manifestType
            FROM episodes e
            JOIN series s ON s.id = e.seriesId
            LEFT JOIN windows_episode_extensions x ON x.episodeId = e.id
            WHERE s.sourceId = $source AND s.remoteId = $series
            ORDER BY e.seasonNumber, e.episodeNumber, e.name COLLATE NOCASE;
            """).Bind("$source", seriesKey.SourceId).Bind("$series", seriesKey.NativeId);

        var episodes = new List<VodEpisode>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            episodes.Add(ReadEpisode(reader, seriesKey));
        }

        return episodes;
    }

    public async Task<long> GetEpisodesSyncedAtAsync(VodKey seriesKey, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT episodesSyncedAt FROM series
            WHERE sourceId = $source AND remoteId = $native
            LIMIT 1;
            """).Bind("$source", seriesKey.SourceId).Bind("$native", seriesKey.NativeId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    public async Task<VodEpisode?> GetEpisodeAsync(string nativeId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT COALESCE(e.remoteId, 's' || e.seasonNumber || 'e' || e.episodeNumber),
                   s.sourceId, s.remoteId, e.seasonNumber, e.episodeNumber, e.name, e.streamUrl,
                   e.imageUrl, e.plot, e.durationSecs, e.airDateMs, x.airDateOriginal,
                   e.containerExt, e.httpHeaders, e.drmConfig, e.manifestType
            FROM episodes e
            JOIN series s ON s.id = e.seriesId
            LEFT JOIN windows_episode_extensions x ON x.episodeId = e.id
            WHERE e.remoteId = $native
               OR (e.remoteId IS NULL AND 's' || e.seasonNumber || 'e' || e.episodeNumber = $native)
            ORDER BY e.id
            LIMIT 1;
            """).Bind("$native", nativeId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var seriesKey = new VodKey(reader.GetInt64(1), reader.GetString(2));
        return new VodEpisode(
            reader.GetString(0),
            seriesKey,
            reader.GetInt32(3),
            reader.GetInt32(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetInt32(9),
            AirDateOf(reader, 10, 11),
            ContainerExt: reader.IsDBNull(12) ? null : reader.GetString(12),
            HttpHeaders: reader.IsDBNull(13) ? null : reader.GetString(13),
            DrmConfig: reader.IsDBNull(14) ? null : reader.GetString(14),
            ManifestType: reader.IsDBNull(15) ? null : reader.GetString(15));
    }

    private static (string Table, string ExtTable, string IdColumn, string SyncColumn, string FtsTable) KindTables(VodKind kind) =>
        kind == VodKind.Movie
            ? ("movies", "windows_movie_extensions", "movieId", "syncMovies", "movies_fts")
            : ("series", "windows_series_extensions", "seriesId", "syncSeries", "series_fts");

    private static string TitleSelectColumns(VodKind kind)
    {
        var streamUrl = kind == VodKind.Movie ? "t.streamUrl" : "''";
        var duration = kind == VodKind.Movie ? "t.durationSecs" : "NULL";
        var container = kind == VodKind.Movie ? "t.containerExt" : "NULL";
        var headers = kind == VodKind.Movie ? "t.httpHeaders" : "NULL";
        var drm = kind == VodKind.Movie ? "t.drmConfig" : "NULL";
        var manifest = kind == VodKind.Movie ? "t.manifestType" : "NULL";
        var genres = kind == VodKind.Movie ? "x.genresJson" : "NULL"; // series extensions carry no genresJson column
        return $"""
            SELECT t.sourceId, COALESCE(t.remoteId, ''), t.name, COALESCE(cat.name, ''), {streamUrl},
                   t.posterUrl, t.backdropUrl, t.year, t.rating, {duration}, t.plot, {genres},
                   COALESCE(t.addedAt, 0), COALESCE(x.providerName, src.name),
                   {container}, {headers}, {drm}, {manifest}, cat.remoteId, cat.sortOrder,
                   COALESCE(x.nameSearch, ''), COALESCE(x.sortKey, '')
            """;
    }

    private static (string Sql, List<(string Name, object Value)> Bindings) BuildGetSql(VodKey key, VodKind kind)
    {
        var (table, extTable, idColumn, syncColumn, _) = KindTables(kind);
        var sql = TitleSelectColumns(kind) + $"""
             FROM {table} t
             JOIN sources src ON src.id = t.sourceId
             LEFT JOIN categories cat ON cat.id = t.categoryId
             LEFT JOIN {extTable} x ON x.{idColumn} = t.id
            WHERE t.sourceId = $source AND t.remoteId = $native
            LIMIT 1;
            """;
        _ = syncColumn;
        return (sql, [("$source", key.SourceId), ("$native", key.NativeId)]);
    }

    private static (string Sql, List<(string Name, object Value)> Bindings) BuildListSql(
        VodFilter filter,
        bool includePaging,
        IReadOnlySet<string> excluded,
        bool includeOrder = true)
    {
        var (table, extTable, idColumn, syncColumn, ftsTable) = KindTables(filter.Kind);
        var sql = new StringBuilder(TitleSelectColumns(filter.Kind));
        sql.Append($"""
             FROM {table} t
             JOIN sources src ON src.id = t.sourceId
             LEFT JOIN categories cat ON cat.id = t.categoryId
             LEFT JOIN {extTable} x ON x.{idColumn} = t.id
            """);
        var bindings = new List<(string, object)>();
        var where = new List<string> { $"src.{syncColumn} = 1" };

        if (!string.IsNullOrEmpty(filter.Category) && !VodCategoryKeys.IsSpecial(filter.Category))
        {
            where.Add("COALESCE(cat.name, '') = $category");
            bindings.Add(("$category", filter.Category));
        }

        // Global search (All categories) runs over the Room FTS4 index like Mobile's
        // searchListFts: every term is a prefix term, implicit AND. Loss accepted there (and
        // only there): mid-word substring no longer matches. Category/Favorites/History
        // searches keep the folded LIKE below, exactly like Mobile's folder-scoped DAOs.
        // Tokenless input (Build == null) also keeps the LIKE path below, with literal escaping.
        var fts = filter.GlobalSearch ? FtsQuery.Build(filter.Search) : null;
        if (fts is not null)
        {
            where.Add($"t.id IN (SELECT rowid FROM {ftsTable} WHERE {ftsTable} MATCH $fts)");
            bindings.Add(("$fts", fts));
        }
        else if (CatalogText.LikePattern(filter.Search) is { } pattern)
        {
            // Folded substring search with literal escaping of %, _ and \ (W8-4): LikePattern
            // returns null exactly when the folded term is empty, which here means no filter.
            where.Add("COALESCE(x.nameSearch, '') LIKE $search ESCAPE '\\'");
            bindings.Add(("$search", pattern));
        }

        var mediaType = filter.Kind == VodKind.Movie ? "MOVIE" : "SERIES";
        if (string.Equals(filter.Category, VodCategoryKeys.Favorites, StringComparison.Ordinal))
        {
            sql.Append($" INNER JOIN favorites f ON f.profileId = $profile AND f.mediaType = '{mediaType}' AND f.itemId = t.id");
            bindings.Add(("$profile", filter.ProfileId));
        }
        else if (string.Equals(filter.Category, VodCategoryKeys.History, StringComparison.Ordinal))
        {
            sql.Append($" INNER JOIN watch_history h ON h.profileId = $profile AND h.mediaType = '{mediaType}' AND h.itemId = t.id");
            bindings.Add(("$profile", filter.ProfileId));
        }

        // Hidden titles are per profile (Windows-only state, same table the library store writes).
        where.Add("NOT EXISTS (SELECT 1 FROM windows_vod_hidden h WHERE h.profileId = $hiddenProfile AND h.itemKey = t.sourceId || ':' || COALESCE(t.remoteId, ''))");
        bindings.Add(("$hiddenProfile", filter.ProfileId));

        // Locked categories stay hidden until the PIN gate unlocks them for this session.
        const string LockedCheck = "COALESCE((SELECT locked FROM windows_vod_locked_categories l WHERE l.categoryName = COALESCE(cat.name, '')), 0) = 0";
        if (filter.UnlockedCategories is { Count: > 0 })
        {
            var unlocked = filter.UnlockedCategories.ToArray();
            var terms = new List<string>();
            for (var i = 0; i < unlocked.Length; i++)
            {
                terms.Add($"COALESCE(cat.name, '') = $unlocked{i}");
                bindings.Add(($"unlocked{i}", unlocked[i]));
            }

            where.Add("(" + LockedCheck + " OR " + string.Join(" OR ", terms) + ")");
        }
        else
        {
            where.Add(LockedCheck);
        }

        if (excluded.Count > 0)
        {
            var names = excluded.OrderBy(name => name, StringComparer.Ordinal).ToArray();
            var parameters = new string[names.Length];
            for (var i = 0; i < names.Length; i++)
            {
                parameters[i] = "$vodExcluded" + i.ToString(CultureInfo.InvariantCulture);
                bindings.Add((parameters[i], names[i]));
            }

            where.Add("COALESCE(cat.name, '') NOT IN (" + string.Join(", ", parameters) + ")");
        }

        sql.Append(" WHERE ").Append(string.Join(" AND ", where));

        var order = filter.Sort switch
        {
            VodSort.Name => "COALESCE(x.nameSearch, ''), t.sourceId, COALESCE(t.remoteId, '')",
            VodSort.Rating => "COALESCE(t.rating, 0) DESC, COALESCE(x.nameSearch, '')",
            VodSort.Added => "COALESCE(t.addedAt, 0) DESC, COALESCE(x.nameSearch, '')",
            _ => "COALESCE(x.sortKey, ''), t.sourceId, COALESCE(t.remoteId, '')"
        };
        if (includeOrder)
        {
            sql.Append(" ORDER BY ").Append(order);
        }

        if (includePaging)
        {
            sql.Append(" LIMIT $limit OFFSET $offset");
            bindings.Add(("$limit", Math.Clamp(filter.Limit, 1, 1000)));
            bindings.Add(("$offset", Math.Max(0, filter.Offset)));
        }

        return (sql.ToString(), bindings);
    }

    private static void AppendExclusion(
        StringBuilder sql,
        SqliteCommand command,
        IReadOnlySet<string> excluded,
        int counter)
    {
        _ = counter;
        if (excluded.Count == 0)
        {
            return;
        }

        var names = excluded.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var parameters = new string[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            parameters[i] = "$vodExcluded" + i.ToString(CultureInfo.InvariantCulture);
            command.Parameters.AddWithValue(parameters[i], names[i]);
        }

        sql.Append("\n  AND COALESCE(cat.name, '') NOT IN (" + string.Join(", ", parameters) + ")");
    }

    private static void AddParameters(SqliteCommand command, List<(string Name, object Value)> bindings)
    {
        foreach (var (name, value) in bindings)
        {
            command.Parameters.AddWithValue(name, value);
        }
    }

    private static VodTitle ReadTitle(SqliteDataReader reader, VodKind kind) => new(
        new VodKey(reader.GetInt64(0), reader.GetString(1)),
        kind,
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetInt32(7),
        reader.IsDBNull(8) ? null : reader.GetDouble(8),
        reader.IsDBNull(9) ? null : reader.GetInt32(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? null : reader.GetString(11),
        reader.GetInt64(12),
        reader.GetString(13),
        ContainerExt: reader.IsDBNull(14) ? null : reader.GetString(14),
        HttpHeaders: reader.IsDBNull(15) ? null : reader.GetString(15),
        DrmConfig: reader.IsDBNull(16) ? null : reader.GetString(16),
        ManifestType: reader.IsDBNull(17) ? null : reader.GetString(17),
        CategoryRemoteId: reader.IsDBNull(18) ? null : reader.GetString(18),
        CategorySortOrder: reader.IsDBNull(19) ? null : reader.GetInt32(19));

    private static VodEpisode ReadEpisode(SqliteDataReader reader, VodKey seriesKey) => new(
        reader.GetString(0),
        seriesKey,
        reader.GetInt32(1),
        reader.GetInt32(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetInt32(7),
        AirDateOf(reader, 8, 9),
        ContainerExt: reader.IsDBNull(10) ? null : reader.GetString(10),
        HttpHeaders: reader.IsDBNull(11) ? null : reader.GetString(11),
        DrmConfig: reader.IsDBNull(12) ? null : reader.GetString(12),
        ManifestType: reader.IsDBNull(13) ? null : reader.GetString(13));

    private static string? AirDateOf(SqliteDataReader reader, int msIndex, int originalIndex)
    {
        if (!reader.IsDBNull(originalIndex))
        {
            return reader.GetString(originalIndex);
        }

        var ms = reader.IsDBNull(msIndex) ? (long?)null : reader.GetInt64(msIndex);
        return CatalogConversions.UnixMsToAirDate(ms);
    }
}

/// <summary>
/// Applies the global category allowlist regex (+ kids policy) to VOD category names on
/// MobileDatabase. VOD categories are Room <c>categories</c> rows (MOVIE/SERIES); excluded names
/// are resolved from those rows. Nothing is deleted: changing the regex is immediately reversible.
/// </summary>
internal static class MobileVodVisibility
{
    internal static async Task<HashSet<string>> ExcludedNamesAsync(
        SqliteConnection connection,
        bool kidsOnly,
        CancellationToken ct)
    {
        var (pattern, showAll) = await MobileCategoryVisibility
            .ReadPreferencesAsync(connection, ct).ConfigureAwait(false);
        var regex = showAll ? null : CategoryNameFilter.Compile(pattern);

        var excluded = new HashSet<string>(StringComparer.Ordinal);
        await using var command = connection.Command("""
            SELECT DISTINCT name FROM categories WHERE mediaType IN ('MOVIE', 'SERIES');
            """);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            if (kidsOnly && AdultCategoryClassifier.IsAdult(name))
            {
                excluded.Add(name);
            }
            else if (regex is not null && !CategoryNameFilter.IsMatch(name, regex))
            {
                excluded.Add(name);
            }
        }

        return excluded;
    }
}
