using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Mobile/LegacySourceMerge Catalog portion on one MobileDatabase transaction. Moves a duplicate
/// source's Live + VOD + series + episodes + categories + profile links into a canonical source.
/// Source+remote conflicts keep the canonical row; legacy-only rows are retained. For conflicting
/// series, canonical episodes win per-series remote id (or season/episode when remote id is blank);
/// legacy-only episodes are moved rather than discarded. No independently committed transaction is
/// opened. Profile user-data key remapping outside Catalog remains Wave 3. External EPG programme
/// rows are removed only when the legacy source itself is deleted by the caller.
/// </summary>
public static class MobileLegacySourceMerge
{
    public static async Task MergeCatalogOnConnectionAsync(
        SqliteConnection connection,
        long canonicalId,
        IReadOnlyList<long> legacyIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(legacyIds);
        if (legacyIds.Count == 0) { return; }

        foreach (var legacyId in legacyIds.Distinct())
        {
            if (legacyId == canonicalId) { continue; }

            await MergeProfileLinksAsync(connection, canonicalId, legacyId, ct).ConfigureAwait(false);
            await MergeCategoriesAsync(connection, canonicalId, legacyId, ct).ConfigureAwait(false);
            await MergeChannelsAsync(connection, canonicalId, legacyId, ct).ConfigureAwait(false);
            await MergeMoviesAsync(connection, canonicalId, legacyId, ct).ConfigureAwait(false);
            await MergeSeriesAsync(connection, canonicalId, legacyId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Full source merge + delete legacy sources; caller supplies outer atomic transaction.</summary>
    public static async Task MergeSourcesOnConnectionAsync(
        SqliteConnection connection,
        long canonicalId,
        IReadOnlyList<long> legacyIds,
        CancellationToken ct = default)
    {
        await MergeCatalogOnConnectionAsync(connection, canonicalId, legacyIds, ct).ConfigureAwait(false);
        foreach (var legacyId in legacyIds.Distinct())
        {
            if (legacyId == canonicalId) { continue; }
            await using (var epg = connection.Command("DELETE FROM epg_programmes WHERE sourceId = $id").Bind("$id", legacyId))
            { await epg.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }
            await using var source = connection.Command("DELETE FROM sources WHERE id = $id").Bind("$id", legacyId);
            await source.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task MergeProfileLinksAsync(SqliteConnection connection, long target, long source, CancellationToken ct)
    {
        await using (var copy = connection.Command("""
            INSERT OR IGNORE INTO profile_source (profileId, sourceId)
            SELECT profileId, $target FROM profile_source WHERE sourceId = $source
            """).Bind("$target", target).Bind("$source", source))
        { await copy.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }
        await using var remove = connection.Command("DELETE FROM profile_source WHERE sourceId = $source").Bind("$source", source);
        await remove.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task MergeCategoriesAsync(SqliteConnection connection, long target, long source, CancellationToken ct)
    {
        var rows = new List<CategoryRow>();
        await using (var read = connection.Command("""
            SELECT id, mediaType, name, remoteId, sortOrder FROM categories WHERE sourceId = $source ORDER BY id
            """).Bind("$source", source))
        await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add(new CategoryRow(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetInt32(4)));
            }
        }

        foreach (var row in rows)
        {
            var existingId = await FindCategoryAsync(connection, target, row, ct).ConfigureAwait(false);
            if (existingId is { } canonicalCategoryId)
            {
                await RemapCategoryReferencesAsync(connection, row.Id, canonicalCategoryId, ct).ConfigureAwait(false);
                await using var delete = connection.Command("DELETE FROM categories WHERE id = $id").Bind("$id", row.Id);
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await using var move = connection.Command("UPDATE categories SET sourceId = $target WHERE id = $id")
                    .Bind("$target", target).Bind("$id", row.Id);
                await move.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task<long?> FindCategoryAsync(SqliteConnection connection, long target, CategoryRow row, CancellationToken ct)
    {
        await using var find = connection.Command("""
            SELECT id FROM categories
            WHERE sourceId = $target AND mediaType = $type
              AND (
                    (remoteId IS NOT NULL AND remoteId = $remote)
                 OR remoteId = $name
                 OR name = $name
                 OR name = $remote
              )
            ORDER BY id LIMIT 1
            """).Bind("$target", target).Bind("$type", row.MediaType).Bind("$remote", row.RemoteId ?? row.Name).Bind("$name", row.Name);
        var value = await find.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task RemapCategoryReferencesAsync(SqliteConnection connection, long legacyCategoryId, long canonicalCategoryId, CancellationToken ct)
    {
        foreach (var table in new[] { "channels", "movies", "series" })
        {
            await using var update = connection.Command($"UPDATE {table} SET categoryId = $target WHERE categoryId = $source") // fixed identifiers
                .Bind("$target", canonicalCategoryId).Bind("$source", legacyCategoryId);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task MergeChannelsAsync(SqliteConnection connection, long target, long source, CancellationToken ct)
    {
        var ids = new List<(long Id, string? RemoteId)>();
        await using (var read = connection.Command("SELECT id, remoteId FROM channels WHERE sourceId = $source ORDER BY id").Bind("$source", source))
        await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            { ids.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1))); }
        }

        foreach (var row in ids)
        {
            if (row.RemoteId is not null && await ScalarIdAsync(connection,
                    "SELECT id FROM channels WHERE sourceId=$target AND remoteId=$remote LIMIT 1",
                    target, row.RemoteId, ct).ConfigureAwait(false) is not null)
            {
                await using var delete = connection.Command("DELETE FROM channels WHERE id = $id").Bind("$id", row.Id);
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            else
            {
                var entity = await ChannelDao.GetByIdAsync(connection, row.Id, ct).ConfigureAwait(false);
                if (entity is null) { continue; }
                entity.SourceId = target;
                entity.ContentHash = MobileContentHash.Channel(entity);
                await ChannelDao.UpdateAllAsync(connection, [entity], ct).ConfigureAwait(false);
                // UpdateAll also rewrites sourceId; source matching conflict was checked above.
            }
        }
    }

    private static async Task MergeMoviesAsync(SqliteConnection connection, long target, long source, CancellationToken ct)
    {
        var ids = new List<(long Id, string RemoteId)>();
        await using (var read = connection.Command("SELECT id, remoteId FROM movies WHERE sourceId = $source ORDER BY id").Bind("$source", source))
        await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            { ids.Add((reader.GetInt64(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1))); }
        }

        foreach (var row in ids)
        {
            if (await ScalarIdAsync(connection, "SELECT id FROM movies WHERE sourceId=$target AND remoteId=$remote LIMIT 1", target, row.RemoteId, ct).ConfigureAwait(false) is not null)
            {
                await using var delete = connection.Command("DELETE FROM movies WHERE id = $id").Bind("$id", row.Id);
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            else
            {
                var entity = await MovieDao.GetByIdAsync(connection, row.Id, ct).ConfigureAwait(false);
                if (entity is null) { continue; }
                entity.SourceId = target;
                entity.ContentHash = MobileContentHash.Movie(entity);
                await MovieDao.UpdateAllNormalizedAsync(connection, [entity], ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task MergeSeriesAsync(SqliteConnection connection, long target, long source, CancellationToken ct)
    {
        var ids = new List<(long Id, string RemoteId)>();
        await using (var read = connection.Command("SELECT id, remoteId FROM series WHERE sourceId = $source ORDER BY id").Bind("$source", source))
        await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            { ids.Add((reader.GetInt64(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1))); }
        }

        foreach (var row in ids)
        {
            if (await ScalarIdAsync(connection, "SELECT id FROM series WHERE sourceId=$target AND remoteId=$remote LIMIT 1", target, row.RemoteId, ct).ConfigureAwait(false) is { } canonicalSeriesId)
            {
                await MergeConflictingSeriesEpisodesAsync(connection, canonicalSeriesId, row.Id, ct).ConfigureAwait(false);
                await using var delete = connection.Command("DELETE FROM series WHERE id = $id").Bind("$id", row.Id);
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            else
            {
                var entity = await SeriesDao.GetSeriesByIdAsync(connection, row.Id, ct).ConfigureAwait(false);
                if (entity is null) { continue; }
                entity.SourceId = target;
                entity.ContentHash = MobileContentHash.Series(entity);
                await SeriesDao.UpdateSeriesNormalizedAsync(connection, [entity], ct).ConfigureAwait(false);
                // seriesId on seasons/episodes is unchanged; only series.sourceId moves.
            }
        }
    }

    private static async Task MergeConflictingSeriesEpisodesAsync(SqliteConnection connection, long canonicalSeriesId, long legacySeriesId, CancellationToken ct)
    {
        var incoming = await SeriesDao.EpisodesBySeriesOnceAsync(connection, legacySeriesId, ct).ConfigureAwait(false);
        foreach (var episode in incoming.OrderBy(episode => episode.Id))
        {
            var remoteId = string.IsNullOrWhiteSpace(episode.RemoteId) ? null : episode.RemoteId;
            long? existingId = remoteId is null
                ? await FindEpisodeBySeasonAsync(connection, canonicalSeriesId, episode.SeasonNumber, episode.EpisodeNumber, ct).ConfigureAwait(false)
                : await ScalarIdAsync(connection, "SELECT id FROM episodes WHERE seriesId=$target AND remoteId=$remote LIMIT 1", canonicalSeriesId, remoteId, ct).ConfigureAwait(false);

            if (existingId is not null)
            {
                await using var delete = connection.Command("DELETE FROM episodes WHERE id = $id").Bind("$id", episode.Id);
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                continue;
            }

            var seasonId = await FindOrCreateSeasonAsync(connection, canonicalSeriesId, episode.SeasonNumber, ct).ConfigureAwait(false);
            await using var move = connection.Command("""
                UPDATE episodes SET seriesId = $target, seasonId = $season WHERE id = $id
                """).Bind("$target", canonicalSeriesId).Bind("$season", seasonId).Bind("$id", episode.Id);
            await move.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task<long?> FindEpisodeBySeasonAsync(SqliteConnection connection, long seriesId, int season, int episode, CancellationToken ct)
    {
        await using var find = connection.Command("""
            SELECT id FROM episodes
            WHERE seriesId=$target AND (remoteId IS NULL OR remoteId='') AND seasonNumber=$season AND episodeNumber=$episode
            LIMIT 1
            """).Bind("$target", seriesId).Bind("$season", season).Bind("$episode", episode);
        var value = await find.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> FindOrCreateSeasonAsync(SqliteConnection connection, long seriesId, int seasonNumber, CancellationToken ct)
    {
        await using (var find = connection.Command("SELECT id FROM seasons WHERE seriesId = $series AND seasonNumber = $season LIMIT 1")
            .Bind("$series", seriesId).Bind("$season", seasonNumber))
        {
            var value = await find.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (value is not null and not DBNull) { return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture); }
        }

        await using (var insert = connection.Command("""
            INSERT INTO seasons (seriesId, seasonNumber, name, remoteId) VALUES ($series, $season, $name, NULL)
            """).Bind("$series", seriesId).Bind("$season", seasonNumber).Bind("$name", seasonNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)))
        { await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }

        await using var id = connection.Command("SELECT id FROM seasons WHERE seriesId = $series AND seasonNumber = $season")
            .Bind("$series", seriesId).Bind("$season", seasonNumber);
        return Convert.ToInt64(await id.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long?> ScalarIdAsync(SqliteConnection connection, string sql, long target, string remote, CancellationToken ct)
    {
        await using var command = connection.Command(sql).Bind("$target", target).Bind("$remote", remote);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed record CategoryRow(long Id, string MediaType, string Name, string? RemoteId, int SortOrder);
}
