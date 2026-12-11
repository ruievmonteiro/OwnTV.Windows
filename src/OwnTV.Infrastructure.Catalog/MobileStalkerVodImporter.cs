using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// MobileDatabase Stalker VOD importer (movies + series titles, episodes on demand), mirroring the
/// verified mobile core: the portal catalog is walked outside the transaction, and source + profile
/// links + titles + categories + Windows extensions + FTS + per-kind prune + legacy-source merge +
/// merge/metadata hooks are published in one atomic
/// <see cref="MobileCatalogUnitOfWork.PromoteSourceAsync" /> transaction on the same source row the
/// live importer (<see cref="MobileStalkerCatalogImporter" />) uses. No legacy StorageDatabase.
///
/// Series episodes are fetched on demand (<see cref="ImportSeriesEpisodesAsync" />), exactly like
/// the lazy Xtream path: a titles-only sync therefore never prunes stored episodes
/// (<c>pruneEpisodes: false</c>); <c>applyEpisodes</c> removes stale rows when episodes are synced.
/// An empty/unreachable portal catalog leaves the existing library intact, as in the legacy importer.
/// </summary>
public sealed class MobileStalkerVodImporter(
    IStalkerVodSource source,
    MobileDatabase database)
    : IVodImporter
{
    public const string Kind = MobileStalkerSources.Kind;

    private readonly IStalkerVodSource _source = source ?? throw new ArgumentNullException(nameof(source));
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public Task<VodImportResult> ImportAsync(VodImportRequest request, CancellationToken ct = default) =>
        ImportAsync(request, ct, includeMovies: true, includeSeries: true, profileIds: null);

    public async Task<VodImportResult> ImportAsync(
        VodImportRequest request,
        CancellationToken ct,
        bool includeMovies,
        bool includeSeries,
        IReadOnlyList<long>? profileIds = null,
        Func<SqliteConnection, long, CancellationToken, Task>? merge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? sourceMerge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);
        if (!includeMovies && !includeSeries)
        {
            return new VodImportResult(0, 0, 0);
        }

        var stopwatch = Stopwatch.StartNew();

        // Portal walk + parsing happen outside the promotion transaction.
        var batch = await _source.ListAllAsync(ct, request.Progress).ConfigureAwait(false);
        var warnings = batch.Warnings.ToList();
        var filteredTitles = batch.Titles
            .Where(title => title.Kind == VodKind.Movie ? includeMovies : includeSeries)
            .ToArray();
        var filteredKeys = filteredTitles.Select(title => title.Key.Value).ToHashSet(StringComparer.Ordinal);
        var filteredEpisodes = batch.Episodes
            .Where(episode => filteredKeys.Contains(episode.SeriesKey.Value))
            .ToArray();

        if (filteredTitles.Length == 0)
        {
            // Empty or unreachable catalogue: keep the existing library intact.
            if (warnings.Count == 0)
            {
                warnings.Add("The portal returned no movie or series titles.");
            }

            stopwatch.Stop();
            return new VodImportResult(0, 0, 0, warnings);
        }

        if (!filteredTitles.Any(title => title.Kind == request.Kind))
        {
            warnings.Add($"The portal returned no {request.Kind.ToString().ToLowerInvariant()} titles.");
        }

        var categories = filteredTitles
            .Select(t => t.CategoryName)
            .Distinct(StringComparer.Ordinal)
            .Count();

        var descriptor = new CatalogSourceDescriptor(
            request.SourceName,
            Kind,
            _source.PortalUrl,
            _source.PortalUrl,
            PreserveProviderConfig: true);

        // Legacy split sources (`vod-stalker*`) for this portal merge into the canonical source
        // inside the same transaction (Mobile `MobileLegacySourceMerge`); canonical rows win
        // conflicts and legacy-only rows are retained, then the legacy sources are deleted.
        Func<SqliteConnection, long, CancellationToken, Task> composedMerge = async (connection, sourceId, token) =>
        {
            var legacyIds = await FindLegacySourceIdsAsync(connection, sourceId, _source.PortalUrl, token)
                .ConfigureAwait(false);
            if (legacyIds.Count > 0)
            {
                await MobileLegacySourceMerge.MergeSourcesOnConnectionAsync(connection, sourceId, legacyIds, token)
                    .ConfigureAwait(false);
            }

            if (merge is not null)
            {
                await merge(connection, sourceId, token).ConfigureAwait(false);
            }
        };

        if (!request.ReplaceExisting)
        {
            // Legacy parity: the source is ensured (and legacy splits merged) but titles are not
            // written; the caller gets the counts the portal advertised.
            await MobileCatalogUnitOfWork.PromoteSourceAsync(
                _database,
                descriptor,
                [],
                [],
                [],
                ct,
                replaceVod: false,
                pruneVod: false,
                replaceLive: false,
                preserveProviderConfig: true,
                profileIds: profileIds,
                merge: composedMerge,
                sourceMerge: sourceMerge,
                metadata: metadata).ConfigureAwait(false);
            stopwatch.Stop();
            return new VodImportResult(filteredTitles.Length, filteredEpisodes.Length, categories, warnings);
        }

        var promotion = await MobileCatalogUnitOfWork.PromoteSourceAsync(
            _database,
            descriptor,
            [],
            filteredTitles,
            filteredEpisodes,
            ct,
            replaceVod: false,
            // Per-kind prune only when both kinds were synced (legacy rule); kinds absent from this
            // promotion are never wiped. Episodes are never pruned by a titles-only sync.
            pruneVod: request.PruneMissing && includeMovies && includeSeries,
            replaceLive: false,
            preserveProviderConfig: true,
            profileIds: profileIds,
            merge: composedMerge,
            sourceMerge: sourceMerge,
            metadata: metadata,
            pruneEpisodes: false).ConfigureAwait(false);

        var result = new VodImportResult(
            filteredTitles.Length,
            filteredEpisodes.Length,
            categories,
            warnings);
        request.Progress?.Report(new PlaylistImportProgress(
            result.Titles,
            result.Titles,
            result.Titles + result.Episodes,
            request.SourceName));
        stopwatch.Stop();
        _ = promotion;
        return result;
    }

    /// <summary>
    /// Series-only episodes on demand: fetch one show's episodes from the portal, then apply them
    /// with Mobile <c>applyEpisodes</c> semantics (row ids preserved, stale/duplicate rows removed,
    /// <c>episodesSyncedAt</c> stamped) in one transaction. Show artwork and pictures reused within
    /// the series are dropped from episode stills, as in Mobile <c>EpisodeStills</c>.
    /// </summary>
    /// <param name="sourceId">Mobile catalog source id of the Stalker portal.</param>
    /// <param name="seriesNativeId"><c>s:&lt;id&gt;</c> series native id, or the raw portal id.</param>
    public async Task<IReadOnlyList<VodEpisode>> ImportSeriesEpisodesAsync(
        long sourceId,
        string seriesNativeId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(seriesNativeId);
        var remoteId = seriesNativeId.StartsWith("s:", StringComparison.Ordinal)
            ? seriesNativeId[2..]
            : seriesNativeId;
        if (string.IsNullOrWhiteSpace(remoteId))
        {
            return [];
        }

        var nativeId = "s:" + remoteId;
        var fetched = await _source.ListEpisodesAsync(remoteId, ct).ConfigureAwait(false);
        var seriesKey = new VodKey(sourceId, nativeId);
        var incoming = fetched
            .Select(episode => episode with { SeriesKey = seriesKey })
            .ToList();
        if (incoming.Count == 0)
        {
            return [];
        }

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            long seriesId;
            await using (var find = conn.Command("SELECT id FROM series WHERE sourceId=$source AND remoteId=$remote LIMIT 1")
                .Bind("$source", sourceId).Bind("$remote", nativeId))
            {
                var value = await find.ExecuteScalarAsync(token).ConfigureAwait(false);
                if (value is null or DBNull)
                {
                    throw new InvalidOperationException("Series does not exist.");
                }

                seriesId = Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }

            var showArt = new HashSet<string>(StringComparer.Ordinal);
            await using (var art = conn.Command("SELECT posterUrl, backdropUrl FROM series WHERE id = $id").Bind("$id", seriesId))
            await using (var reader = await art.ExecuteReaderAsync(token).ConfigureAwait(false))
            {
                if (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    if (!reader.IsDBNull(0) && reader.GetString(0).Length > 0) { showArt.Add(reader.GetString(0)); }
                    if (!reader.IsDBNull(1) && reader.GetString(1).Length > 0) { showArt.Add(reader.GetString(1)); }
                }
            }

            var entityEpisodes = incoming.Select(episode => new EpisodeEntity
            {
                SeriesId = seriesId,
                SeasonNumber = episode.SeasonNumber,
                EpisodeNumber = episode.EpisodeNumber,
                Name = episode.Name,
                Plot = episode.Plot,
                StreamUrl = episode.StreamUrl,
                DurationSecs = episode.DurationSecs,
                RemoteId = string.IsNullOrWhiteSpace(episode.NativeId) ? null : episode.NativeId,
                ContainerExt = episode.ContainerExt,
                ImageUrl = episode.StillUrl,
                AirDateMs = CatalogConversions.AirDateToUnixMs(episode.AirDate),
                HttpHeaders = episode.HttpHeaders,
                DrmConfig = episode.DrmConfig,
                ManifestType = episode.ManifestType,
            }).ToList();

            var kept = MobileEpisodeStills.KeepOwn(entityEpisodes, showArt);

            // Seasons are materialized + linked like the eager M3U/Xtream paths
            // (`MobileVodWriter.EnsureSeasonAsync`); `applyEpisodes` itself only merges episodes.
            var seasonNumbers = kept.Select(episode => episode.SeasonNumber).Distinct().OrderBy(n => n).ToList();
            var seasonIds = await SeriesDao.UpsertSeasonsReturnIdsAsync(
                conn,
                seasonNumbers.Select(seasonNumber => new SeasonEntity
                {
                    SeriesId = seriesId,
                    SeasonNumber = seasonNumber,
                    Name = seasonNumber.ToString(CultureInfo.InvariantCulture),
                }).ToList(),
                token).ConfigureAwait(false);
            var seasonIdByNumber = seasonNumbers
                .Zip(seasonIds, (number, id) => (number, id))
                .Where(pair => pair.id > 0)
                .ToDictionary(pair => pair.number, pair => pair.id);
            foreach (var episode in kept)
            {
                episode.SeasonId = seasonIdByNumber.GetValueOrDefault(episode.SeasonNumber);
                episode.SeasonId = episode.SeasonId == 0 ? null : episode.SeasonId;
            }

            await MobileSeriesRepository.ApplyEpisodesAsync(
                conn, seriesId, kept, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return incoming;
    }

    /// <summary>Legacy <c>vod-stalker*</c> source ids for this portal, excluding the canonical row.</summary>
    private static async Task<IReadOnlyList<long>> FindLegacySourceIdsAsync(
        SqliteConnection connection,
        long canonicalId,
        string? portalUrl,
        CancellationToken ct)
    {
        var normalized = MobileStalkerSources.Normalize(portalUrl);
        var ids = new List<long>();
        await using var read = connection.Command("""
            SELECT s.id, s.url, w.originalKind
            FROM sources s
            LEFT JOIN windows_source_extensions w ON w.sourceId = s.id
            WHERE s.type = 'STALKER' AND s.id <> $canonical
            ORDER BY s.id
            """).Bind("$canonical", canonicalId);
        await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var originalKind = reader.IsDBNull(2) ? null : reader.GetString(2);
            var isLegacy = originalKind is not null &&
                originalKind.StartsWith("vod-stalker", StringComparison.OrdinalIgnoreCase);
            var url = reader.IsDBNull(1) ? null : reader.GetString(1);
            if (isLegacy &&
                string.Equals(MobileStalkerSources.Normalize(url), normalized, StringComparison.OrdinalIgnoreCase))
            {
                ids.Add(reader.GetInt64(0));
            }
        }

        return ids;
    }
}
