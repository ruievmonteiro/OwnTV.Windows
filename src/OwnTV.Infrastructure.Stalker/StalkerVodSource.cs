using System.Collections.Concurrent;
using System.Threading;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>Reads Stalker movie and series catalogs and resolves their single-use links.</summary>
public sealed class StalkerVodSource : IStalkerVodSource
{
    private const int MaxPageConcurrency = 8;
    private const int DefaultMaxPagesPerCategory = 1000;

    private readonly StalkerPortalClient _client;
    private readonly HttpClient? _ownedClient;
    private readonly int _maxPagesPerCategory;

    public StalkerVodSource(
        StalkerEpgOptions options,
        HttpClient? httpClient = null,
        int maxPagesPerCategory = DefaultMaxPagesPerCategory)
    {
        _ownedClient = httpClient is null ? new HttpClient { Timeout = TimeSpan.FromSeconds(45) } : null;
        _client = new StalkerPortalClient(options, httpClient ?? _ownedClient);
        _maxPagesPerCategory = Math.Max(1, maxPagesPerCategory);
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
                    body = await _client
                        .GetStringAsync(StalkerUris.BuildVodListUri(PortalUrl, series, categoryId, 1), ct)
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
            await pageGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var body = await _client.GetStringAsync(
                    StalkerUris.BuildVodListUri(
                        PortalUrl, request.Kind == VodKind.Series, request.CategoryId, request.Page),
                    ct).ConfigureAwait(false);
                pageTitles = StalkerVodParser.ParsePage(
                    body, request.Kind, request.CategoryName, 0, PortalUrl, PortalUrl).Titles;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                warnings.Add($"Could not read page {request.Page} of '{request.CategoryName}': {ex.Message}");
                return;
            }
            finally
            {
                pageGate.Release();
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

    public async Task<string> ResolveStreamUrlAsync(string cmd, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cmd);

        Exception? lastError = null;
        foreach (var candidate in cmd.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var series in new[] { false, true })
            {
                try
                {
                    var body = await _client.GetStringAsync(
                        StalkerUris.BuildVodStreamUri(PortalUrl, series, candidate), ct).ConfigureAwait(false);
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
