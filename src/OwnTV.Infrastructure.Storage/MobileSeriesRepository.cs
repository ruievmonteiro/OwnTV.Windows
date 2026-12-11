using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// OwnTV Mobile <c>SeriesRepository.applyEpisodes</c> on MobileDatabase. Preserves surviving row
/// ids (watch history/resume/next-episode references), applies exact <see cref="MobileEpisodeMerge" />,
/// removes stale + duplicate episodes, stamps <c>episodesSyncedAt</c>. Call inside one
/// <see cref="MobileTransactions" /> transaction when combining with source/catalog/staging changes.
/// </summary>
public static class MobileSeriesRepository
{
    public static async Task ApplyEpisodesAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        long seriesId,
        IReadOnlyList<EpisodeEntity> incoming,
        long atMs,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(incoming);

        // Same scope as Mobile: `incoming` rows' seriesId is rewritten to this show. Existing reads
        // are for this series; nothing touches any other source/series.
        var normalized = incoming.Select(row =>
        {
            var copy = MobileEpisodeMerge.Copy(row);
            copy.SeriesId = seriesId;
            copy.Id = 0;
            return copy;
        }).ToList();

        var existing = await SeriesDao.EpisodesBySeriesOnceAsync(connection, seriesId, ct).ConfigureAwait(false);
        var plan = MobileEpisodeMerge.Plan(existing, normalized);

        if (plan.Updates.Count > 0)
        {
            await SeriesDao.UpdateEpisodesAsync(connection, plan.Updates, ct).ConfigureAwait(false);
        }

        if (plan.Inserts.Count > 0)
        {
            await SeriesDao.UpsertEpisodesAsync(connection, plan.Inserts, ct).ConfigureAwait(false);
        }

        if (plan.DeleteIds.Count > 0)
        {
            await SeriesDao.DeleteEpisodesByIdsAsync(connection, plan.DeleteIds, ct).ConfigureAwait(false);
        }

        await SeriesDao.MarkEpisodesSyncedAsync(connection, seriesId, atMs, ct).ConfigureAwait(false);

        // userData.resolvePending is intentionally not called here: profile user-data relink is
        // Wave 3; this Catalog layer does not silently create or mutate user data.
    }

    /// <summary>OwnTV Mobile M3U <c>writeEpisodes</c>: create seasons, link <c>seasonId</c>, write extras.</summary>
    public static async Task WriteM3uEpisodesAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        long seriesId,
        IReadOnlyList<EpisodeEntity> incoming,
        ISet<string>? showArt = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(incoming);
        if (incoming.Count == 0)
        {
            return;
        }

        var seasonNumbers = incoming.Select(episode => episode.SeasonNumber).Distinct().OrderBy(n => n).ToList();
        var seasonIds = await SeriesDao.UpsertSeasonsReturnIdsAsync(
            connection,
            seasonNumbers.Select(seasonNumber => new SeasonEntity
            {
                SeriesId = seriesId,
                SeasonNumber = seasonNumber,
                Name = seasonNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }).ToList(),
            ct).ConfigureAwait(false);
        var seasonIdByNumber = seasonNumbers
            .Zip(seasonIds, (number, id) => (number, id))
            .Where(pair => pair.id > 0)
            .ToDictionary(pair => pair.number, pair => pair.id);

        var rows = incoming.Select(episode =>
        {
            var copy = MobileEpisodeMerge.Copy(episode);
            copy.Id = 0;
            copy.SeriesId = seriesId;
            copy.SeasonId = seasonIdByNumber.GetValueOrDefault(episode.SeasonNumber);
            copy.SeasonId = copy.SeasonId == 0 ? null : copy.SeasonId;
            return copy;
        }).ToList();

        await SeriesDao.UpsertEpisodesAsync(connection, MobileEpisodeStills.KeepOwn(rows, showArt), ct).ConfigureAwait(false);
    }
}
