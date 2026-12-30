using System.Collections.Concurrent;
using System.Net;
using System.Threading;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>Reads Stalker movie and series catalogs and resolves their single-use links.</summary>
public sealed class StalkerVodSource : IStalkerVodSource
{
    private const int MaxPageConcurrency = 8;
    private const int DefaultMaxPagesPerCategory = 1000;

    private const int PageAttempts = 4;
    private const int PageRetryDelayMs = 3000;
    private const int MaxRetryAfterMs = 60_000;

    private readonly StalkerPortalClient _client;
    private readonly HttpClient? _ownedClient;
    private readonly int _maxPagesPerCategory;
    private readonly Func<TimeSpan, CancellationToken, Task>? _playbackDelay;
    private readonly Func<TimeSpan, CancellationToken, Task>? _syncDelay;
    private readonly Func<double>? _jitter;

    public StalkerVodSource(
        StalkerEpgOptions options,
        HttpClient? httpClient = null,
        int maxPagesPerCategory = DefaultMaxPagesPerCategory,
        Func<TimeSpan, CancellationToken, Task>? playbackDelay = null,
        Func<TimeSpan, CancellationToken, Task>? syncDelay = null,
        Func<double>? jitter = null)
    {
        _ownedClient = httpClient is null ? new HttpClient { Timeout = TimeSpan.FromSeconds(45) } : null;
        _client = new StalkerPortalClient(options, httpClient ?? _ownedClient);
        _maxPagesPerCategory = Math.Max(1, maxPagesPerCategory);
        _playbackDelay = playbackDelay;
        _syncDelay = syncDelay;
        _jitter = jitter;
    }

    public string PortalUrl => _client.PortalUrl;

    public async Task<VodCatalogBatch> ListAsync(VodKind kind, CancellationToken ct = default)
    {
        var all = await ListAllAsync(ct).ConfigureAwait(false);
        var titles = all.Titles.Where(t => t.Kind == kind).ToArray();
        var keys = titles.Select(t => t.Key.Value).ToHashSet(StringComparer.Ordinal);
        return new VodCatalogBatch(
            titles,
            all.Episodes.Where(e => keys.Contains(e.SeriesKey.Value)).ToArray());
    }

    /// <summary>
    /// Walks VOD and series categories with the paged endpoint used by the mobile core. A show
    /// filed among films (<c>is_series</c>) is split into Series instead of becoming a duplicate film.
    /// Page one of each category discovers its totals; the remaining pages are fetched in parallel.
    /// Like the mobile core, the listing is stored as-is: show episodes are fetched on demand when
    /// the show is opened, instead of issuing one info request per title during the whole sync.
    /// </summary>
    public async Task<VodCatalogBatch> ListAllAsync(
        CancellationToken ct = default,
        IProgress<PlaylistImportProgress>? progress = null)
    {
        var titles = new ConcurrentBag<VodTitle>();
        var warnings = new ConcurrentBag<string>();
        var seen = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        using var pageGate = new SemaphoreSlim(MaxPageConcurrency);
        var pending = new List<(string CategoryId, string CategoryName, VodKind Kind, int Page)>();
        var titlesRead = 0;
        var pagesRead = 0;

        void ReportProgress() => progress?.Report(new PlaylistImportProgress(
            Volatile.Read(ref titlesRead), Volatile.Read(ref pagesRead), 0, null));

        foreach (var series in new[] { false, true })
        {
            IReadOnlyList<(string Id, string Title)> categories = [];
            try
            {
                var body = await _client
                    .GetStringAsync(StalkerUris.BuildVodCategoriesUri(PortalUrl, series), ct)
                    .ConfigureAwait(false);
                categories = StalkerVodParser.ParseCategories(body)
                    .Where(c => !string.IsNullOrWhiteSpace(c.Id) && c.Id != "*")
                    .ToArray();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // A portal with no series section (or a transient failure) must not lose films.
                warnings.Add($"Could not read {(series ? "series" : "movie")} categories: {ex.Message}");
            }

            if (categories.Count == 0)
            {
                categories = [("*", "All")];
            }

            var kind = series ? VodKind.Series : VodKind.Movie;
            foreach (var (categoryId, categoryName) in categories)
            {
                ct.ThrowIfCancellationRequested();
                string body;
                try
                {
                    body = await FetchPageBodyAsync(
                        () => _client.GetStringAsync(
                            StalkerUris.BuildVodListUri(PortalUrl, series, categoryId, 1), ct), ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    warnings.Add($"Could not read {kind} category '{categoryName}': {ex.Message}");
                    continue;
                }

                var parsed = StalkerVodParser.ParsePage(
                    body, kind, categoryName, 0, PortalUrl, PortalUrl);
                if (parsed.Titles.Count == 0)
                {
                    continue;
                }

                AddTitles(parsed.Titles, seen, titles);
                Interlocked.Add(ref titlesRead, parsed.Titles.Count);
                Interlocked.Increment(ref pagesRead);
                ReportProgress();

                var perPage = Math.Max(parsed.MaxPageItems, parsed.Titles.Count);
                if (parsed.TotalItems <= 0 || perPage <= 0)
                {
                    continue;
                }

                var pages = Math.Min((parsed.TotalItems + perPage - 1) / perPage, _maxPagesPerCategory);
                for (var page = 2; page <= pages; page++)
                {
                    pending.Add((categoryId, categoryName, kind, page));
                }
            }
        }

        async Task FetchPageAsync((string CategoryId, string CategoryName, VodKind Kind, int Page) request)
        {
            IReadOnlyList<VodTitle> pageTitles;
            try
            {
                // Each attempt takes a gate slot; the backoff between attempts holds none (Core).
                async Task<string> FetchOnceAsync()
                {
                    await pageGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        return await _client.GetStringAsync(
                            StalkerUris.BuildVodListUri(
                                PortalUrl, request.Kind == VodKind.Series, request.CategoryId, request.Page),
                            ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        pageGate.Release();
                    }
                }

                var body = await FetchPageBodyAsync(FetchOnceAsync, ct).ConfigureAwait(false);
                pageTitles = StalkerVodParser.ParsePage(
                    body, request.Kind, request.CategoryName, 0, PortalUrl, PortalUrl).Titles;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                warnings.Add($"Could not read page {request.Page} of '{request.CategoryName}': {ex.Message}");
                return;
            }

            AddTitles(pageTitles, seen, titles);
            Interlocked.Add(ref titlesRead, pageTitles.Count);
            if (Interlocked.Increment(ref pagesRead) % 10 == 0)
            {
                ReportProgress();
            }
        }

        await Task.WhenAll(pending.Select(FetchPageAsync)).ConfigureAwait(false);

        if (titles.IsEmpty && warnings.IsEmpty)
        {
            warnings.Add("The portal returned no movie or series titles.");
        }

        return new VodCatalogBatch(
            titles.OrderBy(t => t.Kind).ThenBy(t => t.CategoryName).ThenBy(t => t.Name).ToArray(),
            [],
            warnings.OrderBy(warning => warning, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// Port of the Core <c>StalkerSyncer.backoffMs</c> (1.0.73): wait before retry
    /// <paramref name="attempt"/> (1-based) is 3s/6s/12s spread ±20% by <paramref name="jitter"/>
    /// (0..1), or the portal's Retry-After when it asks for longer (capped at 60s). A shorter
    /// Retry-After — some portals send 0 with every 429 — is never taken over our own wait.
    /// </summary>
    public static TimeSpan PageBackoff(int attempt, TimeSpan? retryAfter, double jitter)
    {
        var shift = Math.Clamp(attempt - 1, 0, 4);
        var baseMs = PageRetryDelayMs << shift;
        var own = TimeSpan.FromMilliseconds(baseMs * (0.8 + 0.4 * jitter));
        var theirs = retryAfter is { } value
            ? TimeSpan.FromMilliseconds(Math.Clamp(value.TotalMilliseconds, 0, MaxRetryAfterMs))
            : TimeSpan.Zero;
        return own >= theirs ? own : theirs;
    }

    /// <summary>Port of the Core transient classification for sync page fetches.</summary>
    private static bool IsTransientSyncError(Exception ex, CancellationToken ct) => ex switch
    {
        // HttpClient timeout surfaces as a cancellation the caller did not ask for.
        OperationCanceledException => !ct.IsCancellationRequested,
        StalkerHttpException http => http.StatusCode is { } code && IsTransientStatus(code),
        // Connection-level faults (reset, DNS, TLS): the response never arrived.
        HttpRequestException => true,
        _ => false,
    };

    private static bool IsTransientStatus(HttpStatusCode status)
    {
        var code = (int)status;
        return status is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests ||
            code is >= 500 and <= 599;
    }

    /// <summary>
    /// Fetches one sync page with the Core retry policy: transient errors (429/403/5xx and broken
    /// connections) are retried up to 4 attempts with <see cref="PageBackoff"/> between them;
    /// anything else propagates at once. The fetch delegate owns any concurrency slot per attempt,
    /// so a backoff wait never holds one. Callers keep their existing skip-with-warning outcome.
    /// </summary>
    private async Task<string> FetchPageBodyAsync(Func<Task<string>> fetch, CancellationToken ct)
    {
        var delay = _syncDelay ?? Task.Delay;
        var attempt = 1;
        while (true)
        {
            try
            {
                return await fetch().ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransientSyncError(ex, ct) && attempt < PageAttempts)
            {
                var wait = PageBackoff(
                    attempt,
                    (ex as StalkerHttpException)?.RetryAfter,
                    (_jitter ?? Random.Shared.NextDouble)());
                await delay(wait, ct).ConfigureAwait(false);
                attempt++;
            }
        }
    }

    /// <summary>Portals whose film file lookup lists other titles (Core 1.0.73 memo, per portal; not persisted).</summary>
    private readonly ConcurrentDictionary<string, byte> _sourcesWithoutFileLists = new(StringComparer.Ordinal);

    public async Task<string> ResolveStreamUrlAsync(string cmd, CancellationToken ct = default, bool isEpisode = false, int? episodeNumber = null, string? movieId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cmd);

        var candidates = cmd.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Direct-play portals embed the final URL in the cmd: play it as-is, no create_link and no
        // file lookup (Core). Series episodes are the exception: they always go through create_link.
        if (!isEpisode)
        {
            foreach (var candidate in candidates)
            {
                var direct = StalkerUris.StripCmdPrefix(candidate);
                if (StalkerUris.IsDirectPlayUrl(direct))
                {
                    return direct;
                }
            }
        }

        // Films first link their portal file (/media/file_<id>.mpg), as a MAG box does (Core
        // 1.0.73); when the lookup yields no usable file cmd, the stored candidates below are the
        // fallback, exactly as before.
        var filmCmd = isEpisode ? null : await FilmFileCmdAsync(movieId, candidates, ct).ConfigureAwait(false);
        var ordered = filmCmd is null ? candidates : [filmCmd, .. candidates];

        Exception? lastError = null;
        foreach (var candidate in ordered)
        {
            foreach (var series in new[] { false, true })
            {
                try
                {
                    var body = await StalkerPlaybackRetry.RunAsync(
                        () => _client.GetStringAsync(
                            StalkerUris.BuildVodStreamUri(
                                PortalUrl, series, candidate, isEpisode ? episodeNumber : null), ct),
                        _playbackDelay, ct).ConfigureAwait(false);
                    var resolved = StalkerVodParser.ResolveStream(body);
                    if (!string.IsNullOrWhiteSpace(resolved))
                    {
                        return resolved;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    lastError = ex;
                }
            }
        }

        throw new InvalidOperationException(
            "O portal não devolveu um stream de vídeo.", lastError);
    }

    /// <summary>
    /// The film's first file cmd, or null to link the stored catalogue candidates as before.
    /// Port of the Core <c>filmFileCmd</c>: a portal that answers with other titles instead of
    /// files does so for every film (and each lookup costs it seconds), so it is not asked again
    /// for this portal until the process restarts. Any lookup failure falls back the same way;
    /// cancellation propagates.
    /// </summary>
    private async Task<string?> FilmFileCmdAsync(string? movieId, IReadOnlyList<string> candidates, CancellationToken ct)
    {
        var ownerId = NormalizeMovieId(movieId) ?? RecoverMovieId(candidates);
        if (string.IsNullOrWhiteSpace(ownerId) || _sourcesWithoutFileLists.ContainsKey(PortalUrl))
        {
            return null;
        }

        try
        {
            var body = await StalkerPlaybackRetry.RunAsync(
                () => _client.GetStringAsync(StalkerUris.BuildVodFileListUri(PortalUrl, ownerId), ct),
                _playbackDelay, ct).ConfigureAwait(false);
            var (cmd, listsOtherTitles) = StalkerVodParser.ParseVodFileLookup(body, ownerId);
            if (listsOtherTitles)
            {
                _sourcesWithoutFileLists.TryAdd(PortalUrl, 0);
            }

            return cmd;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Strips the catalog key prefix (`m:`/`s:`) from a native id, when present.</summary>
    private static string? NormalizeMovieId(string? movieId)
    {
        var id = movieId?.Trim();
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return id.Length > 2 && id[1] == ':' && id[0] is 'm' or 'M' or 's' or 'S'
            ? id[2..]
            : id;
    }

    /// <summary>
    /// Recovers the native movie id from a stored fallback candidate (`vod_id &lt;id&gt; filename:…`)
    /// when the caller did not thread one — read-only, the persisted format is unchanged.
    /// </summary>
    private static string? RecoverMovieId(IReadOnlyList<string> candidates)
    {
        foreach (var candidate in candidates)
        {
            var trimmed = StalkerUris.StripCmdPrefix(candidate);
            if (trimmed.StartsWith("vod_id ", StringComparison.OrdinalIgnoreCase) &&
                trimmed.Length > "vod_id ".Length)
            {
                var rest = trimmed["vod_id ".Length..].Trim();
                var id = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(id))
                {
                    return id;
                }
            }
        }

        return null;
    }

    /// <summary>Fetches one show's episodes only when its detail page is opened.</summary>
    public async Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(string nativeId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeId);

        string? body = null;
        foreach (var series in new[] { true, false })
        {
            try
            {
                body = await _client.GetStringAsync(
                    StalkerUris.BuildVodInfoUri(PortalUrl, series, nativeId), ct).ConfigureAwait(false);
                break;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Shows filed among films use type=vod for their info on some portals.
            }
        }

        if (body is null)
        {
            return [];
        }

        var title = new VodTitle(
            new VodKey(0, "s:" + nativeId), VodKind.Series, nativeId, string.Empty, string.Empty);
        return StalkerVodParser.ParseInfo(body, title, PortalUrl).Episodes;
    }

    private static void AddTitles(
        IReadOnlyList<VodTitle> batch,
        ConcurrentDictionary<string, byte> seen,
        ConcurrentBag<VodTitle> titles)
    {
        foreach (var title in batch)
        {
            if (seen.TryAdd(title.Key.Value, 0))
            {
                titles.Add(title);
            }
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _ownedClient?.Dispose();
    }
}
