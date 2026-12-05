using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Vod;

/// <summary>
/// Builds and serves the TMDB Trending showcase for Home. One snapshot per IPTV source is refreshed
/// every five to eight days; a failed refresh keeps the previous snapshot. The service never blocks
/// the UI: callers start <see cref="WarmAllAsync"/> in the background.
/// </summary>
public sealed class TrendingService(
    IVodQuery query,
    ITrendingStore store,
    ITmdbTrendingClient tmdb,
    ISourceRepository sources,
    IVodLibraryStore library)
{
    private const long DayMs = 24 * 60 * 60 * 1000;
    private const int EnrichPacingMs = 1200;
    private static readonly TimeSpan CandidateTtl = TimeSpan.FromDays(1);

    private readonly IVodQuery _query = query;
    private readonly ITrendingStore _store = store;
    private readonly ITmdbTrendingClient _tmdb = tmdb;
    private readonly ISourceRepository _sources = sources;
    private readonly IVodLibraryStore _library = library;
    private readonly TrendingMatcher _matcher = new(query);
    private readonly Dictionary<VodKind, (long AtMs, IReadOnlyList<TrendingCandidate> Items)> _candidateCache = [];
    private readonly Dictionary<(VodKind Kind, int TmdbId), VodMetadata?> _detailsCache = [];

    /// <summary>Gate from <c>metadata_source</c>; false means TMDB metadata is disabled.</summary>
    public bool Enabled { get; set; } = true;

    private string _language = "en-US";

    /// <summary>TMDB language tag used for the Trending feed.</summary>
    public string Language
    {
        get => _language;
        set
        {
            if (!string.Equals(_language, value, StringComparison.Ordinal))
            {
                _language = value;
                _candidateCache.Clear();
                _detailsCache.Clear();
            }
        }
    }

    public Action<Exception>? OnError { get; set; }

    /// <summary>Raised when at least one snapshot changed and Home should reload.</summary>
    public event EventHandler? Changed;

    // ---------------------------------------------------------------- refresh

    /// <summary>Refreshes every source whose deadline elapsed. Returns how many snapshots changed.</summary>
    public Task<int> WarmAllAsync(CancellationToken ct = default) => WarmAllAsync(false, ct);

    /// <summary>
    /// Rebuilds every source now, ignoring the per-source deadline and the cached Trending feed,
    /// so Settings → TMDB API can force a re-sync. Returns how many snapshots changed.
    /// </summary>
    public Task<int> RefreshNowAsync(CancellationToken ct = default)
    {
        _candidateCache.Clear();
        _detailsCache.Clear();
        return WarmAllAsync(true, ct);
    }

    private async Task<int> WarmAllAsync(bool force, CancellationToken ct)
    {
        if (!Enabled || !await _tmdb.IsConfiguredAsync(ct).ConfigureAwait(false))
        {
            return 0;
        }

        var all = await _sources.ListAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var changed = 0;
        foreach (var source in all)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await WarmAsync(source, now, force, ct).ConfigureAwait(false))
                {
                    changed++;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                OnError?.Invoke(ex);
            }
        }

        if (changed > 0)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return changed;
    }

    private async Task<bool> WarmAsync(Source source, long now, bool force, CancellationToken ct)
    {
        var existing = await _store.GetAsync(source.Id, ct).ConfigureAwait(false);
        if (!force && existing is not null &&
            string.Equals(existing.Language, Language, StringComparison.Ordinal) &&
            now < existing.NextRefreshAtMs)
        {
            return false;
        }

        var candidates = await FetchCandidatesAsync(ct).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            // Transport/key failure: preserve the previous snapshot, or retry tomorrow when there is none.
            if (existing is null || existing.Status == TrendingSnapshotStatus.NeverBuilt)
            {
                await _store.SaveAsync(new TrendingSnapshot(
                    source.Id,
                    TrendingSnapshotStatus.NeverBuilt,
                    Language,
                    now,
                    now,
                    now + DayMs,
                    []), ct).ConfigureAwait(false);
            }

            return false;
        }

        var selected = await _matcher.MatchAsync(candidates, ct).ConfigureAwait(false);
        if (selected.Count < TrendingMatcher.MinEligibleItems)
        {
            // One extra page only when the first page did not find enough provider-playable titles.
            var extra = await FetchPageAsync(2, ct).ConfigureAwait(false);
            if (extra.Count > 0)
            {
                selected = await _matcher.MatchAsync(candidates.Concat(extra).ToArray(), ct)
                    .ConfigureAwait(false);
            }
        }

        selected = await EnrichAsync(selected, ct).ConfigureAwait(false);

        var status = selected.Count >= TrendingMatcher.MinEligibleItems
            ? TrendingSnapshotStatus.Ready
            : TrendingSnapshotStatus.BelowThreshold;
        await _store.SaveAsync(new TrendingSnapshot(
            source.Id,
            status,
            Language,
            now,
            now,
            now + NextIntervalMs(source.Id, now),
            selected), ct).ConfigureAwait(false);
        return true;
    }

    private static long NextIntervalMs(long sourceId, long now)
    {
        // Deterministic jitter per source and day: two sources never refresh on the same schedule.
        var seed = unchecked((int)(sourceId * 2654435761L) ^ (int)(now / DayMs));
        var days = 5 + new Random(seed).Next(0, 4);
        return days * DayMs;
    }

    private async Task<IReadOnlyList<TrendingCandidate>> FetchCandidatesAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var combined = new List<TrendingCandidate>();
        foreach (var kind in new[] { VodKind.Movie, VodKind.Series })
        {
            if (_candidateCache.TryGetValue(kind, out var cached) &&
                now - cached.AtMs < CandidateTtl.TotalMilliseconds)
            {
                combined.AddRange(cached.Items);
                continue;
            }

            var items = await _tmdb.TrendingAsync(kind, 1, ct).ConfigureAwait(false);
            if (items.Count > 0)
            {
                // Never cache an empty page: a transient failure must not hide Trending for a whole day.
                _candidateCache[kind] = (now, items);
            }

            combined.AddRange(items);
        }

        return combined;
    }

    private async Task<IReadOnlyList<TrendingCandidate>> FetchPageAsync(int page, CancellationToken ct)
    {
        var items = new List<TrendingCandidate>();
        foreach (var kind in new[] { VodKind.Movie, VodKind.Series })
        {
            items.AddRange(await _tmdb.TrendingAsync(kind, page, ct).ConfigureAwait(false));
        }

        return items;
    }

    private async Task<IReadOnlyList<TrendingItem>> EnrichAsync(
        IReadOnlyList<TrendingItem> items,
        CancellationToken ct)
    {
        if (!Enabled || items.Count == 0)
        {
            return items;
        }

        var enriched = new List<TrendingItem>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = items[i];
            try
            {
                if (!_detailsCache.TryGetValue((item.Kind, item.TmdbId), out var details))
                {
                    details = await _tmdb.DetailsAsync(item.TmdbId, item.Kind, ct).ConfigureAwait(false);
                    _detailsCache[(item.Kind, item.TmdbId)] = details;
                    if (i < items.Count - 1)
                    {
                        await Task.Delay(EnrichPacingMs, ct).ConfigureAwait(false);
                    }
                }

                if (details is not null)
                {
                    item = item with
                    {
                        PosterUrl = details.TitleArtUrl ?? item.PosterUrl,
                        BackdropUrl = details.BackdropUrl ?? item.BackdropUrl,
                        Overview = details.Overview ?? item.Overview,
                        Rating = details.Rating ?? item.Rating,
                        TrailerKey = details.TrailerKey ?? item.TrailerKey,
                        Year = details.Year ?? item.Year,
                        LogoUrl = details.LogoUrl ?? item.LogoUrl
                    };
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                OnError?.Invoke(ex);
            }

            enriched.Add(item);
        }

        return enriched;
    }

    // ------------------------------------------------------------------- read

    /// <summary>
    /// Resolves the first source with a publishable snapshot into Home tiles, applying hidden items,
    /// kids filtering and locked categories. Returns an empty list when Trending is unavailable.
    /// </summary>
    public async Task<IReadOnlyList<HomeVodTile>> HomeAsync(
        long profileId,
        bool kidsOnly,
        CancellationToken ct = default)
    {
        if (!Enabled || !await _tmdb.IsConfiguredAsync(ct).ConfigureAwait(false))
        {
            return [];
        }

        var all = await _sources.ListAsync(ct).ConfigureAwait(false);
        var hidden = await _library.ListHiddenAsync(profileId, ct).ConfigureAwait(false);
        var locked = await _library.ListLockedCategoriesAsync(ct).ConfigureAwait(false);
        var movieFavorites = await _library.ListFavoritesAsync(profileId, VodKind.Movie, ct)
            .ConfigureAwait(false);
        var seriesFavorites = await _library.ListFavoritesAsync(profileId, VodKind.Series, ct)
            .ConfigureAwait(false);

        foreach (var source in all)
        {
            var snapshot = await _store.GetAsync(source.Id, ct).ConfigureAwait(false);
            if (snapshot is null ||
                snapshot.Status != TrendingSnapshotStatus.Ready ||
                snapshot.Items.Count < TrendingMatcher.MinEligibleItems)
            {
                continue;
            }

            var tiles = new List<HomeVodTile>(snapshot.Items.Count);
            foreach (var item in snapshot.Items)
            {
                if (hidden.Contains(item.ItemKey) ||
                    !VodKey.TryParse(item.ItemKey, out var key))
                {
                    continue;
                }

                var title = await _query.GetAsync(key, ct).ConfigureAwait(false);
                if (title is null ||
                    !AdultCategoryClassifier.Allows(kidsOnly, title.CategoryName) ||
                    locked.Contains(title.CategoryName))
                {
                    continue;
                }

                var subtitle = string.Join(" · ", new[]
                {
                    (item.Year ?? title.Year)?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    title.CategoryName
                }.Where(value => !string.IsNullOrWhiteSpace(value)));

                var favorites = item.Kind == VodKind.Movie ? movieFavorites : seriesFavorites;
                tiles.Add(new HomeVodTile(
                    title,
                    null,
                    item.ItemKey,
                    subtitle,
                    0,
                    item.PosterUrl ?? item.BackdropUrl ?? title.PosterUrl ?? title.BackdropUrl,
                    item.TrailerKey,
                    favorites.Contains(item.ItemKey),
                    0,
                    item.Overview,
                    item.BackdropUrl ?? title.BackdropUrl,
                    item.LogoUrl,
                    item.TrendingRank > 0 ? item.TrendingRank : item.Position + 1));
            }

            if (tiles.Count >= TrendingMatcher.MinEligibleItems)
            {
                return tiles;
            }
        }

        return [];
    }
}
