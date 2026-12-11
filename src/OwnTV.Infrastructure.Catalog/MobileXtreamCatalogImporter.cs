using System.Diagnostics;
using System.Globalization;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// MobileDatabase Xtream Live + VOD + series importer. All provider/network reads + parsing happen
/// before promotion. Source + profile links + Live + movies + series + seasons + episodes +
/// categories + extras + FTS + replacement/prune + invalidation + metadata hooks are promoted in one
/// atomic <see cref="MobileCatalogUnitOfWork.PromoteSourceAsync" /> transaction. No legacy
/// StorageDatabase/owntv.db, no staged external rollback, no consumer activation.
///
/// By default series episodes remain lazy, matching verified OwnTV Mobile Xtream series sync; caller
/// can request <paramref name="fetchSeriesEpisodes" /> on <see cref="ImportAsync" /> for full eager
/// series + episodes promotion, or use <see cref="ImportSeriesEpisodesAsync" />. No episodes are
/// pruned unless episodes are included in this promotion.
/// </summary>
public sealed class MobileXtreamCatalogImporter(IXtreamClient client, MobileDatabase database)
{
    private readonly IXtreamClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));
    private readonly MobileCatalogWriter _writer = new(database ?? throw new ArgumentNullException(nameof(database)));

    public async Task<XtreamLibraryImportResult> ImportAsync(
        XtreamImportRequest request,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default,
        Func<long, bool, Task>? onCommitted = null,
        IReadOnlyList<long>? profileIds = null,
        bool preserveProviderConfig = false,
        bool fetchSeriesEpisodes = false,
        Func<Microsoft.Data.Sqlite.SqliteConnection, long, CancellationToken, Task>? merge = null,
        Func<Microsoft.Data.Sqlite.SqliteConnection, long, CancellationToken, Task>? sourceMerge = null,
        Func<Microsoft.Data.Sqlite.SqliteConnection, long, CancellationToken, Task>? metadata = null,
        ChannelNameCleanupSettings? channelNameCleanup = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ServerUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Username);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Password);

        var stopwatch = Stopwatch.StartNew();
        var serverUrl = request.ServerUrl.Trim();
        var username = request.Username.Trim();
        var password = request.Password;
        var account = new XtreamAccount(
            serverUrl,
            username,
            password,
            request.PreferHls,
            UserAgent: string.IsNullOrWhiteSpace(request.UserAgent) ? null : request.UserAgent.Trim());
        var baseUrl = XtreamUrl.Base(account);
        var existingSourceId = await _writer.FindXtreamSourceIdAsync(baseUrl, username, ct).ConfigureAwait(false);
        var existing = existingSourceId is { } existingId ? await ReadExistingSourceAsync(existingId, ct).ConfigureAwait(false) : null;

        var priorityLive = request.Live == SyncScopeChoice.Now;
        var priorityMovies = request.Movies == SyncScopeChoice.Now;
        var prioritySeries = request.Series == SyncScopeChoice.Now;
        var priorityAny = priorityLive || priorityMovies || prioritySeries;
        var enabledLive = request.Live != SyncScopeChoice.Off;
        var enabledMovies = request.Movies != SyncScopeChoice.Off;
        var enabledSeries = request.Series != SyncScopeChoice.Off;

        XtreamAccountDetails? details = null;
        if (priorityAny)
        {
            details = await _client.AccountStatusAsync(account, ct).ConfigureAwait(false);
            if (!details.AuthOk) { throw new InvalidOperationException("The Xtream account was rejected by the server."); }
        }

        var zoneId = details?.ServerTimeZone ?? request.ServerTimeZone ?? existing?.ServerTimeZone;
        if (details?.ServerTimeZone is { } providerZone)
        { zoneId = XtreamServerTimeZone.ToTimeZone(providerZone)?.Id ?? providerZone; }

        var source = new CatalogSourceDescriptor(
            request.SourceName.Trim(),
            "xtream",
            baseUrl,
            baseUrl,
            username,
            password,
            string.IsNullOrWhiteSpace(request.UserAgent) ? null : request.UserAgent.Trim(),
            string.IsNullOrWhiteSpace(request.Referer) ? null : request.Referer.Trim(),
            request.PreferHls,
            existing?.CatchupDays ?? request.CatchupDays,
            request.CatchupPreferHls,
            zoneId,
            existing?.GiveUpMs ?? request.GiveUpMs,
            preserveProviderConfig,
            enabledLive,
            enabledMovies,
            enabledSeries);

        var live = new List<CatalogChannelDraft>();
        var titles = new List<VodTitle>();
        var episodes = new List<VodEpisode>();
        var parsed = 0;
        var skipped = 0;
        var linesRead = 0;
        var categoryCounts = new List<string>();

        if (priorityLive)
        {
            var liveCategories = new Dictionary<string, (string Name, int Order)>(StringComparer.Ordinal);
            var categoryOrder = 0;
            await foreach (var category in _client.CategoriesAsync(account, "live", ct).ConfigureAwait(false))
            { liveCategories[category.Id] = (category.Name, categoryOrder++); }

            var incomingNativeIds = new HashSet<string>(StringComparer.Ordinal);
            var order = 0;
            await foreach (var item in _client.LiveStreamsAsync(account, null, ct).ConfigureAwait(false))
            {
                linesRead++;
                if (string.IsNullOrWhiteSpace(item.StreamId) || string.IsNullOrWhiteSpace(item.Name)) { skipped++; continue; }

                var epgKey = string.IsNullOrWhiteSpace(item.EpgChannelId) ? item.Name.Trim() : item.EpgChannelId.Trim();
                var nativeId = $"{epgKey}#xtream:{item.StreamId}";
                if (!incomingNativeIds.Add(nativeId)) { skipped++; continue; }

                var categoryRemoteId = item.CategoryId;
                var categoryName = categoryRemoteId is { } cid && liveCategories.TryGetValue(cid, out var category)
                    ? category.Name
                    : string.Empty;
                var sessionCategoryName = string.IsNullOrWhiteSpace(categoryName) ? "Sem categoria" : categoryName.Trim();
                categoryCounts.Add(sessionCategoryName);
                var categorySortOrder = categoryRemoteId is { } orderCid && liveCategories.TryGetValue(orderCid, out var orderedCategory)
                    ? (int?)orderedCategory.Order
                    : null;

                live.Add(new CatalogChannelDraft(
                    nativeId,
                    item.Name.Trim(),
                    categoryName,
                    XtreamUrl.Live(account, item.StreamId, account.PreferHls),
                    item.Icon,
                    false,
                    item.Number?.ToString("0000", CultureInfo.InvariantCulture) ?? item.Name.Trim(),
                    item.Archive || request.CatchupDays > 0,
                    item.ArchiveDays > 0 ? item.ArchiveDays : request.CatchupDays,
                    null,
                    "xtream",
                    0,
                    item.EpgChannelId,
                    item.DirectSource,
                    DrmScheme: null,
                    Number: item.Number,
                    SortOrder: item.Number ?? order,
                    CategoryRemoteId: categoryRemoteId,
                    CategorySortOrder: categorySortOrder));
                order++;
                parsed++;
                if (parsed % 250 == 0)
                { progress?.Report(new PlaylistImportProgress(linesRead, parsed, parsed, item.Name)); }
            }
        }

        if (priorityMovies)
        {
            var categories = new Dictionary<string, (string Name, int Order)>(StringComparer.Ordinal);
            var categoryOrder = 0;
            await foreach (var category in _client.CategoriesAsync(account, "vod", ct).ConfigureAwait(false))
            { categories[category.Id] = (category.Name, categoryOrder++); }

            var incoming = new Dictionary<string, VodTitle>(StringComparer.Ordinal);
            await foreach (var movie in _client.VodStreamsAsync(account, null, ct).ConfigureAwait(false))
            {
                if (string.IsNullOrWhiteSpace(movie.StreamId)) { continue; }
                var nativeId = "movie:" + movie.StreamId;
                if (incoming.ContainsKey(nativeId)) { continue; }
                var categoryRemoteId = movie.CategoryId;
                var categoryName = categoryRemoteId is { } cid && categories.TryGetValue(cid, out var category) ? category.Name : "Movies";
                var categorySortOrder = categoryRemoteId is { } orderCid && categories.TryGetValue(orderCid, out var orderedCategory)
                    ? (int?)orderedCategory.Order
                    : null;
                incoming.Add(nativeId, new VodTitle(
                    new VodKey(0, nativeId),
                    VodKind.Movie,
                    movie.Name.Trim(),
                    categoryName,
                    XtreamUrl.Movie(account, movie.StreamId, movie.ContainerExtension),
                    movie.Icon,
                    null,
                    null,
                    movie.Rating,
                    null,
                    movie.Plot,
                    null,
                    movie.Added ?? 0,
                    request.SourceName,
                    ContainerExt: movie.ContainerExtension,
                    CategoryRemoteId: categoryRemoteId,
                    CategorySortOrder: categorySortOrder));
            }
            titles.AddRange(incoming.Values);
            categoryCounts.AddRange(incoming.Values.Select(title => title.CategoryName));
        }

        if (prioritySeries)
        {
            var categories = new Dictionary<string, (string Name, int Order)>(StringComparer.Ordinal);
            var categoryOrder = 0;
            await foreach (var category in _client.CategoriesAsync(account, "series", ct).ConfigureAwait(false))
            { categories[category.Id] = (category.Name, categoryOrder++); }

            var incoming = new Dictionary<string, VodTitle>(StringComparer.Ordinal);
            var seriesRemoteIds = new List<(string NativeId, string RemoteId)>();
            await foreach (var series in _client.SeriesAsync(account, null, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(series.SeriesId)) { continue; }
                var nativeId = "series:" + series.SeriesId;
                if (incoming.ContainsKey(nativeId)) { continue; }
                var categoryRemoteId = series.CategoryId;
                var categoryName = categoryRemoteId is { } cid && categories.TryGetValue(cid, out var category) ? category.Name : "Series";
                var categorySortOrder = categoryRemoteId is { } orderCid && categories.TryGetValue(orderCid, out var orderedCategory)
                    ? (int?)orderedCategory.Order
                    : null;
                incoming.Add(nativeId, new VodTitle(
                    new VodKey(0, nativeId),
                    VodKind.Series,
                    series.Name.Trim(),
                    categoryName,
                    string.Empty,
                    series.Cover,
                    null,
                    series.Year,
                    series.Rating,
                    null,
                    series.Plot,
                    null,
                    series.Added ?? series.LastModified ?? 0,
                    request.SourceName,
                    CategoryRemoteId: categoryRemoteId,
                    CategorySortOrder: categorySortOrder));
                seriesRemoteIds.Add((nativeId, series.SeriesId));
            }

            titles.AddRange(incoming.Values);
            categoryCounts.AddRange(incoming.Values.Select(title => title.CategoryName));

            if (fetchSeriesEpisodes)
            {
                foreach (var series in seriesRemoteIds)
                {
                    ct.ThrowIfCancellationRequested();
                    var fetched = await _client.EpisodesAsync(account, series.RemoteId, ct).ConfigureAwait(false);
                    episodes.AddRange(ConvertXtreamEpisodes(
                        new VodKey(0, series.NativeId),
                        account,
                        fetched,
                        [])); // `MobileVodWriter`/`MobileEpisodeStills` applies show art + shared filtering per series.
                }
            }
        }

        var replace = request.ReplaceExisting;
        var invalidateEpisodes = prioritySeries || replace; // series sync invalidates cache; full replacement also revalidates survivors.
        Func<Microsoft.Data.Sqlite.SqliteConnection, long, CancellationToken, Task>? composedMerge = async (connection, sourceId, token) =>
        {
            // Legacy parity: scope flags are persisted on every import (SqliteSourceRepository.SaveScopeAsync),
            // not only at insert time, so query visibility follows the latest request.
            await using (var scope = connection.Command("UPDATE sources SET syncLive = $live, syncMovies = $movies, syncSeries = $series WHERE id = $source")
                .Bind("$live", enabledLive ? 1 : 0).Bind("$movies", enabledMovies ? 1 : 0)
                .Bind("$series", enabledSeries ? 1 : 0).Bind("$source", sourceId))
            {
                await scope.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            if (invalidateEpisodes && !fetchSeriesEpisodes)
            {
                await using var invalidate = connection.Command("UPDATE series SET episodesSyncedAt = 0 WHERE sourceId = $source").Bind("$source", sourceId);
                await invalidate.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            else if (fetchSeriesEpisodes)
            {
                var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await using var mark = connection.Command("UPDATE series SET episodesSyncedAt = $at WHERE sourceId = $source")
                    .Bind("$at", at).Bind("$source", sourceId);
                await mark.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            if (merge is not null) { await merge(connection, sourceId, token).ConfigureAwait(false); }
        };

        var promotion = await MobileCatalogUnitOfWork.PromoteSourceAsync(
            _database,
            source,
            live,
            titles,
            episodes,
            ct,
            replaceVod: false,
            pruneVod: replace,
            replaceLive: replace && priorityLive,
            preserveProviderConfig: preserveProviderConfig,
            profileIds: profileIds,
            merge: composedMerge,
            sourceMerge: sourceMerge,
            metadata: metadata,
            channelNameCleanup: channelNameCleanup,
            pruneEpisodes: replace && fetchSeriesEpisodes).ConfigureAwait(false);

        // **Cross-kind scope correction:** PromoteSourceAsync's full `pruneVod` uses incoming kinds;
        // Xtream `request.Live/Movies/Series` controls which sections are included. `replaceLive`
        // above only removes Live when Live was synced. Movies/Series pruning relies on kinds
        // present in this promotion; unselected kinds remain untouched. We never wipe absent kinds.
        var channels = new PlaylistImportResult(
            promotion.SourceId,
            parsed,
            categoryCounts.Distinct(StringComparer.Ordinal).Count(),
            skipped,
            stopwatch.Elapsed);
        var vod = new VodImportResult(
            titles.Count,
            episodes.Count,
            titles.Select(title => title.CategoryName).Distinct(StringComparer.Ordinal).Count());
        progress?.Report(new PlaylistImportProgress(linesRead, parsed, parsed, null));
        stopwatch.Stop();

        if (onCommitted is not null) { await onCommitted(promotion.SourceId, promotion.SourceCreated).ConfigureAwait(false); }

        return new XtreamLibraryImportResult(
            channels,
            vod,
            details ?? new XtreamAccountDetails(null, false, 0, -1, null, true, false, request.ServerTimeZone));
    }

    /// <summary>
    /// Runs only the sections deferred as Later on an already persisted source (legacy
    /// <c>SyncRemainderAsync</c> parity): the stored provider config is reused and only the
    /// requested sections are fetched, then promoted atomically like a normal import. Series
    /// episodes stay lazy.
    /// </summary>
    public async Task SyncRemainderAsync(
        long sourceId,
        XtreamImportRequest request,
        bool live,
        bool movies,
        bool series,
        CancellationToken ct = default)
    {
        if (!live && !movies && !series) return;

        var source = await new MobileSourceRepository(_database).GetAsync(sourceId, ct).ConfigureAwait(false);
        if (source is null || !string.Equals(source.Kind, "xtream", StringComparison.OrdinalIgnoreCase)) return;
        if (string.IsNullOrWhiteSpace(source.Url) ||
            string.IsNullOrWhiteSpace(source.Username) ||
            string.IsNullOrWhiteSpace(source.Password))
        {
            throw new InvalidOperationException("The Xtream account was rejected by the server.");
        }

        var backgroundRequest = request with
        {
            SourceName = source.Name,
            ServerUrl = source.Url,
            Username = source.Username,
            Password = source.Password,
            PreferHls = source.PreferHls,
            CatchupDays = source.CatchupDays,
            CatchupPreferHls = source.CatchupPreferHls,
            UserAgent = source.UserAgent,
            Referer = source.Referer,
            ServerTimeZone = source.ServerTimeZone,
            GiveUpMs = source.GiveUpMs,
            Live = live ? SyncScopeChoice.Now : SyncScopeChoice.Off,
            Movies = movies ? SyncScopeChoice.Now : SyncScopeChoice.Off,
            Series = series ? SyncScopeChoice.Now : SyncScopeChoice.Off,
        };
        await ImportAsync(backgroundRequest, progress: null, ct).ConfigureAwait(false);
    }

    /// <summary>Series-only episodes on demand + `applyEpisodes`, still atomic per source/series + FTS + invalidation.</summary>
    public async Task<IReadOnlyList<VodEpisode>> ImportSeriesEpisodesAsync(
        long sourceId,
        string seriesRemoteId,
        CancellationToken ct = default)
    {
        var source = await ReadExistingSourceAsync(sourceId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Xtream source not found.");
        if (source.Kind is not "XTREAM" || string.IsNullOrWhiteSpace(source.Url) ||
            string.IsNullOrWhiteSpace(source.Username) || string.IsNullOrWhiteSpace(source.Password))
        { throw new InvalidOperationException("The Xtream account was rejected by the server."); }

        var nativeId = seriesRemoteId.StartsWith("series:", StringComparison.Ordinal) ? seriesRemoteId : "series:" + seriesRemoteId;
        var remoteId = seriesRemoteId.StartsWith("series:", StringComparison.Ordinal) ? seriesRemoteId["series:".Length..] : seriesRemoteId;
        if (string.IsNullOrWhiteSpace(remoteId)) { return []; }

        var account = new XtreamAccount(source.Url, source.Username, source.Password, source.PreferHls, source.UserAgent);
        var fetchedXtream = await _client.EpisodesAsync(account, remoteId, ct).ConfigureAwait(false);
        var seriesKey = new VodKey(sourceId, nativeId);
        var showArt = new HashSet<string>(StringComparer.Ordinal);
        // `MobileVodWriter.ApplyEpisodeStillsAsync` reads series art inside transaction.
        var incoming = ConvertXtreamEpisodes(seriesKey, account, fetchedXtream, showArt);
        if (incoming.Count == 0) { return []; }

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            long seriesId;
            await using (var find = conn.Command("SELECT id FROM series WHERE sourceId=$source AND remoteId=$remote LIMIT 1")
                .Bind("$source", sourceId).Bind("$remote", nativeId))
            {
                var value = await find.ExecuteScalarAsync(token).ConfigureAwait(false);
                if (value is null or DBNull) { throw new InvalidOperationException("Series does not exist."); }
                seriesId = Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }

            var entityEpisodes = incoming.Select(episode => new EpisodeEntity
            {
                SeriesId = seriesId,
                SeasonNumber = episode.SeasonNumber,
                EpisodeNumber = episode.EpisodeNumber,
                Name = episode.Name,
                StreamUrl = episode.StreamUrl,
                RemoteId = string.IsNullOrWhiteSpace(episode.NativeId) ? null : episode.NativeId,
                ContainerExt = episode.ContainerExt,
                ImageUrl = episode.StillUrl,
                AirDateMs = CatalogConversions.AirDateToUnixMs(episode.AirDate),
                HttpHeaders = episode.HttpHeaders,
                DrmConfig = episode.DrmConfig,
                ManifestType = episode.ManifestType,
            }).ToList();

            // Seasons are materialized + linked like the eager paths (`MobileVodWriter`); `applyEpisodes` only merges episodes.
            var seasonNumbers = entityEpisodes.Select(episode => episode.SeasonNumber).Distinct().OrderBy(n => n).ToList();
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
            foreach (var entityEpisode in entityEpisodes)
            {
                entityEpisode.SeasonId = seasonIdByNumber.GetValueOrDefault(entityEpisode.SeasonNumber);
                entityEpisode.SeasonId = entityEpisode.SeasonId == 0 ? null : entityEpisode.SeasonId;
            }

            await MobileSeriesRepository.ApplyEpisodesAsync(conn, seriesId, entityEpisodes, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return incoming;
    }

    /// <summary>
    /// Converts verified Xtream provider episodes, mirroring OwnTV Mobile
    /// (<c>VodLibraryService.ConvertXtreamEpisodes</c>): air dates become <c>yyyy-MM-dd</c>
    /// and provider pictures reused within one series or shown as show art are dropped.
    /// </summary>
    public static List<VodEpisode> ConvertXtreamEpisodes(
        VodKey seriesKey,
        XtreamAccount account,
        IReadOnlyList<XtreamEpisode> episodes,
        HashSet<string> showArt)
    {
        // Mobile drops a picture that the same provider reuses within one series (count > 1).
        var uses = episodes
            .Select(episode => episode.ImageUrl)
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .GroupBy(url => url!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        var converted = new List<VodEpisode>();
        foreach (var episode in episodes)
        {
            if (string.IsNullOrWhiteSpace(episode.Id)) { continue; }

            var episodeRemoteId = episode.Id.Trim();
            var stillUrl = episode.ImageUrl;
            if (stillUrl is not null &&
                (uses.GetValueOrDefault(stillUrl, 0) > 1 || showArt.Contains(stillUrl)))
            {
                stillUrl = null;
            }

            var airDate = episode.AirDateMs is { } at
                ? DateTimeOffset.FromUnixTimeMilliseconds(at).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : null;
            converted.Add(new VodEpisode(
                "e:" + episodeRemoteId,
                seriesKey,
                Math.Max(1, episode.SeasonNumber),
                Math.Max(1, episode.EpisodeNumber),
                episode.Title.Trim(),
                XtreamUrl.Episode(account, episodeRemoteId, episode.ContainerExtension),
                stillUrl,
                null,
                null,
                airDate,
                ContainerExt: episode.ContainerExtension));
        }

        return converted;
    }

    private async Task<ExistingXtreamSource?> ReadExistingSourceAsync(long sourceId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT s.type, s.name, s.url, s.username, s.password, s.userAgent, s.serverTimeZone, s.preferHls,
                   COALESCE(w.catchupDays, 0), w.originalGiveUpMs, s.liveTuneTimeoutSecs
            FROM sources s
            LEFT JOIN windows_source_extensions w ON w.sourceId = s.id
            WHERE s.id = $id
            LIMIT 1
            """).Bind("$id", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) { return null; }
        string? Nullable(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
        var originalGiveUpMs = reader.IsDBNull(9) ? (int?)null : reader.GetInt32(9);
        var liveTuneTimeoutSecs = reader.IsDBNull(10) ? (int?)null : reader.GetInt32(10);
        var giveUpMs = originalGiveUpMs ?? CatalogConversions.LiveTuneTimeoutSecsToGiveUpMs(liveTuneTimeoutSecs);
        return new ExistingXtreamSource(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            Nullable(3),
            Nullable(4),
            Nullable(5),
            Nullable(6),
            reader.GetBoolean(7),
            reader.IsDBNull(8) ? 0 : reader.GetInt32(8),
            giveUpMs);
    }

    private sealed record ExistingXtreamSource(
        string Kind,
        string Name,
        string? Url,
        string? Username,
        string? Password,
        string? UserAgent,
        string? ServerTimeZone,
        bool PreferHls,
        int CatchupDays,
        int GiveUpMs);
}
