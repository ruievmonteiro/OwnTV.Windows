using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Vod;

/// <summary>One card in a Home VOD row. Episode cards keep the series key for playback.</summary>
public sealed record HomeVodTile(
    VodTitle Title,
    VodEpisode? Episode,
    string ItemKey,
    string Subtitle,
    double Progress,
    string? ImageUrl,
    string? TrailerKey,
    bool Favorite,
    long ResumeSeconds = 0,
    string? Overview = null,
    string? BackdropUrl = null,
    string? LogoUrl = null,
    int TrendingRank = 0,
    long WatchedAtMs = 0)
{
    public string Name => Episode?.Name ?? Title.Name;

    public string KindLabel => Episode is null ? Title.Kind.ToString() : "Series";
}

/// <summary>
/// The VOD rows on Home, built from real catalog and per-profile state.
/// Movies and series are kept in separate rows; a row with no items must not be shown.
/// KeepWatching holds recently played VOD (movies + series); channels are merged by the caller.
/// </summary>
public sealed record HomeVodRows(
    IReadOnlyList<HomeVodTile> KeepWatching,
    IReadOnlyList<HomeVodTile> ContinueMovies,
    IReadOnlyList<HomeVodTile> ContinueSeries,
    IReadOnlyList<HomeVodTile> FavoriteMovies,
    IReadOnlyList<HomeVodTile> FavoriteSeries);

/// <summary>
/// Reads the library for the Home strip: resume cards newest first, then favourites. Cached TMDB
/// metadata is used first; when a card still has no artwork and TMDB is the selected metadata
/// source, the TMDB poster is fetched once and cached in the library store.
/// </summary>
public sealed class HomeLibraryService(IVodQuery query, IVodLibraryStore store, ITmdbVodClient? tmdb = null)
{
    private readonly ITmdbVodClient? _tmdb = tmdb;

    /// <summary>Mirrors <c>metadata_source</c>; only <c>tmdb</c> enables API lookups.</summary>
    public string MetadataSource { get; set; } = "provider";

    private bool TmdbPostersEnabled =>
        string.Equals(MetadataSource, "tmdb", StringComparison.OrdinalIgnoreCase);

    public async Task<HomeVodRows> BuildAsync(
        long profileId, int limit, bool kidsOnly = false, CancellationToken ct = default)
    {
        var size = Math.Clamp(limit, 1, 12);
        var progress = await store.ListProgressAsync(profileId, ct).ConfigureAwait(false);
        var movieFavorites = await store.ListFavoritesAsync(profileId, VodKind.Movie, ct).ConfigureAwait(false);
        var seriesFavorites = await store.ListFavoritesAsync(profileId, VodKind.Series, ct).ConfigureAwait(false);
        var favorites = movieFavorites.Concat(seriesFavorites).ToHashSet(StringComparer.Ordinal);
        var movieHistory = await store.ListHistoryAsync(profileId, VodKind.Movie, size, ct).ConfigureAwait(false);
        var seriesHistory = await store.ListHistoryAsync(profileId, VodKind.Series, size, ct).ConfigureAwait(false);

        // In-progress VOD (not finished), newest first; split into movies vs series, capped per kind.
        var inProgress = progress.Values
            .Where(item => item.DurationMs > 0 && item.PositionMs > 0 && item.PositionMs < item.DurationMs * 0.95)
            .OrderByDescending(item => item.UpdatedAtMs)
            .ToArray();
        var favoriteMovieKeys = movieFavorites.Take(size).ToArray();
        var favoriteSeriesKeys = seriesFavorites.Take(size).ToArray();
        var keys = inProgress.Select(item => item.ItemKey)
            .Concat(favoriteMovieKeys)
            .Concat(favoriteSeriesKeys)
            .Concat(movieHistory)
            .Concat(seriesHistory)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        // Episode keys ("seriesKey:episode") also need the series-level metadata row (poster, trailer).
        var seriesKeys = keys
            .Select(key =>
            {
                var split = key.IndexOf(':', key.IndexOf(':') + 1);
                return split > 0 ? key[..split] : null;
            })
            .Where(key => key is not null)
            .Select(key => key!);
        var metadataKeys = keys.Concat(seriesKeys).Distinct(StringComparer.Ordinal).ToArray();
        var metadata = TmdbPostersEnabled && metadataKeys.Length > 0
            ? await store.ListMetadataAsync(metadataKeys, ct).ConfigureAwait(false)
            : new Dictionary<string, VodMetadata>(StringComparer.Ordinal);

        // Posters fetched during this build, keyed by title, so the same series is not queried twice.
        var fetched = new Dictionary<string, VodMetadata>(StringComparer.Ordinal);

        var continueMovies = new List<HomeVodTile>();
        var continueSeries = new List<HomeVodTile>();
        foreach (var item in inProgress)
        {
            var tile = await BuildTileAsync(item.ItemKey, favorites, metadata, fetched, progress, kidsOnly, ct).ConfigureAwait(false);
            if (tile is null)
            {
                continue;
            }

            var withProgress = tile with
            {
                Progress = Math.Clamp(100.0 * item.PositionMs / item.DurationMs, 0, 100),
                WatchedAtMs = item.UpdatedAtMs
            };
            var bucket = tile.Title.Kind == VodKind.Series ? continueSeries : continueMovies;
            if (bucket.Count < size)
            {
                bucket.Add(withProgress);
            }

            if (continueMovies.Count >= size && continueSeries.Count >= size)
            {
                break;
            }
        }

        var favoriteMovies = await BuildTilesAsync(
            favoriteMovieKeys, VodKind.Movie, favorites, metadata, fetched, progress, kidsOnly, size, ct).ConfigureAwait(false);
        var favoriteSeries = await BuildTilesAsync(
            favoriteSeriesKeys, VodKind.Series, favorites, metadata, fetched, progress, kidsOnly, size, ct).ConfigureAwait(false);

        // Keep watching: recently played VOD (movies + series), newest first per kind; channels are merged by the caller.
        var keepWatching = await BuildTilesAsync(
            movieHistory.Concat(seriesHistory).Take(size).ToArray(),
            kind: null,
            favorites,
            metadata,
            fetched,
            progress,
            kidsOnly,
            size,
            ct).ConfigureAwait(false);

        return new HomeVodRows(keepWatching, continueMovies, continueSeries, favoriteMovies, favoriteSeries);
    }

    private async Task<List<HomeVodTile>> BuildTilesAsync(
        IReadOnlyList<string> keys,
        VodKind? kind,
        IReadOnlySet<string> favorites,
        IReadOnlyDictionary<string, VodMetadata> metadata,
        Dictionary<string, VodMetadata> fetched,
        IReadOnlyDictionary<string, VodProgress> progress,
        bool kidsOnly,
        int size,
        CancellationToken ct)
    {
        var tiles = new List<HomeVodTile>();
        foreach (var key in keys)
        {
            var tile = await BuildTileAsync(key, favorites, metadata, fetched, progress, kidsOnly, ct).ConfigureAwait(false);
            if (tile is null || (kind is not null && tile.Title.Kind != kind))
            {
                continue;
            }

            tiles.Add(tile);
            if (tiles.Count >= size)
            {
                break;
            }
        }

        return tiles;
    }

    private async Task<(VodTitle? Title, VodEpisode? Episode)> ResolveEpisodeAsync(
        string itemKey,
        CancellationToken ct)
    {
        var first = itemKey.IndexOf(':');
        if (first <= 0)
        {
            return (null, null);
        }

        for (var split = first + 1; split < itemKey.Length - 1; split++)
        {
            if (itemKey[split] != ':' ||
                !VodKey.TryParse(itemKey[..split], out var seriesKey))
            {
                continue;
            }

            var series = await query.GetAsync(seriesKey, ct).ConfigureAwait(false);
            if (series is null || series.Kind != VodKind.Series)
            {
                continue;
            }

            var episodeId = itemKey[(split + 1)..];
            var episodes = await query.ListEpisodesAsync(seriesKey, ct).ConfigureAwait(false);
            var episode = episodes.FirstOrDefault(item =>
                string.Equals(item.NativeId, episodeId, StringComparison.Ordinal));
            return (series, episode);
        }

        return (null, null);
    }

    private async Task<HomeVodTile?> BuildTileAsync(
        string itemKey,
        IReadOnlySet<string> favorites,
        IReadOnlyDictionary<string, VodMetadata> metadata,
        Dictionary<string, VodMetadata> fetched,
        IReadOnlyDictionary<string, VodProgress> progress,
        bool kidsOnly,
        CancellationToken ct)
    {
        VodTitle? title;
        VodEpisode? episode = null;
        var resolvedKey = itemKey;
        if (!VodKey.TryParse(itemKey, out var key))
        {
            return null;
        }

        title = await query.GetAsync(key, ct).ConfigureAwait(false);
        if (title is null)
        {
            // Series native ids can themselves contain ':' (e.g. `6:s:35:35`).
            // Only split off the episode when no catalog title exists for the whole key.
            (title, episode) = await ResolveEpisodeAsync(itemKey, ct).ConfigureAwait(false);
        }

        if (title is null || !AdultCategoryClassifier.Allows(kidsOnly, title.CategoryName))
        {
            return null;
        }

        metadata.TryGetValue(resolvedKey, out var info);
        metadata.TryGetValue(title.Key.Value, out var seriesInfo);
        info ??= seriesInfo;
        var image = info?.TitleArtUrl ?? info?.BackdropUrl ?? title.PosterUrl ?? title.BackdropUrl;
        if (string.IsNullOrWhiteSpace(image) && _tmdb is not null && TmdbPostersEnabled)
        {
            if (!fetched.TryGetValue(title.Key.Value, out var cached))
            {
                cached = await _tmdb.FindAsync(title.Name, title.Year, title.Kind, ct).ConfigureAwait(false);
                if (cached is not null)
                {
                    cached = cached with { ItemKey = title.Key.Value };
                    fetched[title.Key.Value] = cached;
                    await store.SaveMetadataAsync(cached, ct).ConfigureAwait(false);
                }
            }

            if (cached is not null)
            {
                info = cached;
                image = cached.TitleArtUrl ?? cached.BackdropUrl;
            }
        }
        var subtitle = episode is null
            ? string.Join(" · ", new[] { title.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture), title.CategoryName }
                .Where(value => !string.IsNullOrWhiteSpace(value)))
            : string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                "S{0} E{1}",
                episode.SeasonNumber,
                episode.EpisodeNumber);

        progress.TryGetValue(itemKey, out var saved);
        var resumeSeconds = saved is { PositionMs: > 10_000 }
            ? Math.Max(0, saved.PositionMs / 1000 - 10)
            : 0;
        return new HomeVodTile(
            title,
            episode,
            itemKey,
            subtitle,
            0,
            image,
            info?.TrailerKey,
            favorites.Contains(itemKey) || favorites.Contains(title.Key.Value),
            resumeSeconds);
    }
}
