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
    int TrendingRank = 0)
{
    public string Name => Episode?.Name ?? Title.Name;

    public string KindLabel => Episode is null ? Title.Kind.ToString() : "Series";
}

/// <summary>The two VOD rows on Home, built from real catalog and per-profile state.</summary>
public sealed record HomeVodRows(
    IReadOnlyList<HomeVodTile> Continue,
    IReadOnlyList<HomeVodTile> Favorites);

/// <summary>
/// Reads the library for the Home strip: resume cards newest first, then favourites. No metadata
/// fetch happens here; only cached TMDB keys in the library store are used.
/// </summary>
public sealed class HomeLibraryService(IVodQuery query, IVodLibraryStore store)
{
    public async Task<HomeVodRows> BuildAsync(
        long profileId, int limit, bool kidsOnly = false, CancellationToken ct = default)
    {
        var size = Math.Clamp(limit, 1, 12);
        var progress = await store.ListProgressAsync(profileId, ct).ConfigureAwait(false);
        var movieFavorites = await store.ListFavoritesAsync(profileId, VodKind.Movie, ct).ConfigureAwait(false);
        var seriesFavorites = await store.ListFavoritesAsync(profileId, VodKind.Series, ct).ConfigureAwait(false);
        var favorites = movieFavorites.Concat(seriesFavorites).ToHashSet(StringComparer.Ordinal);

        var candidates = progress.Values
            .Where(item => item.DurationMs > 0 && item.PositionMs > 0 && item.PositionMs < item.DurationMs * 0.95)
            .OrderByDescending(item => item.UpdatedAtMs)
            .Take(size)
            .ToArray();
        var favoriteKeys = favorites.Take(size).ToArray();
        var keys = candidates.Select(item => item.ItemKey).Concat(favoriteKeys).Distinct(StringComparer.Ordinal).ToArray();
        var metadata = keys.Length == 0
            ? new Dictionary<string, VodMetadata>(StringComparer.Ordinal)
            : await store.ListMetadataAsync(keys, ct).ConfigureAwait(false);

        var continueWatching = new List<HomeVodTile>();
        foreach (var item in candidates)
        {
            var tile = await BuildTileAsync(item.ItemKey, favorites, metadata, progress, kidsOnly, ct).ConfigureAwait(false);
            if (tile is not null)
            {
                continueWatching.Add(tile with
                {
                    Progress = Math.Clamp(100.0 * item.PositionMs / item.DurationMs, 0, 100)
                });
            }
        }

        var favoriteTiles = new List<HomeVodTile>();
        foreach (var key in favoriteKeys)
        {
            var tile = await BuildTileAsync(key, favorites, metadata, progress, kidsOnly, ct).ConfigureAwait(false);
            if (tile is not null)
            {
                favoriteTiles.Add(tile);
            }
        }

        return new HomeVodRows(continueWatching, favoriteTiles);
    }

    private async Task<HomeVodTile?> BuildTileAsync(
        string itemKey,
        IReadOnlySet<string> favorites,
        IReadOnlyDictionary<string, VodMetadata> metadata,
        IReadOnlyDictionary<string, VodProgress> progress,
        bool kidsOnly,
        CancellationToken ct)
    {
        var first = itemKey.IndexOf(':');
        var second = first < 0 ? -1 : itemKey.IndexOf(':', first + 1);
        if (first <= 0)
        {
            return null;
        }

        VodTitle? title;
        VodEpisode? episode = null;
        var resolvedKey = itemKey;
        if (second > 0 && VodKey.TryParse(itemKey[..second], out var seriesKey))
        {
            title = await query.GetAsync(seriesKey, ct).ConfigureAwait(false);
            if (title is null)
            {
                return null;
            }

            var episodeId = itemKey[(second + 1)..];
            var episodes = await query.ListEpisodesAsync(seriesKey, ct).ConfigureAwait(false);
            episode = episodes.FirstOrDefault(item =>
                string.Equals(item.NativeId, episodeId, StringComparison.Ordinal));
        }
        else
        {
            if (!VodKey.TryParse(itemKey, out var key))
            {
                return null;
            }

            title = await query.GetAsync(key, ct).ConfigureAwait(false);
        }

        if (title is null || !AdultCategoryClassifier.Allows(kidsOnly, title.CategoryName))
        {
            return null;
        }

        metadata.TryGetValue(resolvedKey, out var info);
        metadata.TryGetValue(title.Key.Value, out var seriesInfo);
        info ??= seriesInfo;
        var image = info?.TitleArtUrl ?? info?.BackdropUrl ?? title.PosterUrl ?? title.BackdropUrl;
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
