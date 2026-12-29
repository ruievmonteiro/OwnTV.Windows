using System.Globalization;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;

namespace OwnTV.Desktop.App.Presentation;

/// <summary>
/// Pure mapping from production Home models (<see cref="HomeVodTile"/> / <see cref="HomeVodRows"/>)
/// to presentation models. No I/O and no services. The hero eyebrow defaults to the production
/// "#N in Trending · Movies/Series" text (feed rank, falling back to carousel position+1,
/// as <c>MainWindow</c> renders it); the caller may still override it.
/// </summary>
public static class HomePresentationMapper
{
    /// <summary>Maps one trending tile to a hero item. <paramref name="index"/> is the hero
    /// carousel position; it is only used as the trending-rank fallback (rank stored on the
    /// tile wins, otherwise <c>index + 1</c>), mirroring the production hero number.</summary>
    public static HomeHeroItem ToHeroItem(HomeVodTile tile, int index, string? eyebrow = null)
    {
        ArgumentNullException.ThrowIfNull(tile);

        var title = tile.Title;
        var kind = title?.Kind ?? VodKind.Movie;
        var trendingRank = tile.TrendingRank > 0 ? tile.TrendingRank : Math.Max(0, index) + 1;
        var trailerUrl = BuildTrailerUrl(tile.TrailerKey);
        return new HomeHeroItem(
            Eyebrow: eyebrow ?? $"#{trendingRank} in Trending · {(kind == VodKind.Series ? "Series" : "Movies")}",
            Title: tile.Episode?.Name ?? title?.Name ?? string.Empty,
            Metadata: tile.Subtitle ?? string.Empty,
            Synopsis: !string.IsNullOrWhiteSpace(tile.Overview)
                ? tile.Overview
                : (string.IsNullOrWhiteSpace(title?.Plot) ? string.Empty : title!.Plot!),
            BackdropUrl: !string.IsNullOrWhiteSpace(tile.BackdropUrl) ? tile.BackdropUrl : tile.ImageUrl,
            LogoUrl: tile.LogoUrl,
            TrailerKey: tile.TrailerKey,
            TrailerUrl: trailerUrl,
            HasTrailer: !string.IsNullOrWhiteSpace(trailerUrl),
            Favorite: tile.Favorite,
            Kind: kind,
            TrendingRank: trendingRank,
            ItemKey: ParseVodKey(tile.ItemKey),
            RatingText: FormatRating(title?.Rating));
    }

    /// <summary>Maps one tile to a content-row item, preserving identity, progress and resume.</summary>
    public static HomeContentItem ToContentItem(HomeVodTile tile)
    {
        ArgumentNullException.ThrowIfNull(tile);

        var title = tile.Title;
        var rating = title?.Rating;
        return new HomeContentItem(
            ItemKey: ParseVodKey(tile.ItemKey),
            Name: tile.Episode?.Name ?? title?.Name ?? string.Empty,
            Subtitle: tile.Subtitle ?? string.Empty,
            ImageUrl: tile.ImageUrl,
            Progress: ClampProgress(tile.Progress),
            ResumeSeconds: Math.Max(0, tile.ResumeSeconds),
            HasRating: rating is > 0,
            RatingText: FormatRating(rating),
            Favorite: tile.Favorite,
            Kind: title?.Kind ?? VodKind.Movie,
            IsEpisode: tile.Episode is not null,
            SeasonNumber: tile.Episode?.SeasonNumber,
            EpisodeNumber: tile.Episode?.EpisodeNumber);
    }

    /// <summary>Maps every production row to its presentation row, preserving service order.
    /// A null <paramref name="rows"/> or null/empty collection yields empty rows; null tiles
    /// are skipped and duplicate item keys within one row keep only their first occurrence.</summary>
    public static HomeContentRows ToContentRows(HomeVodRows? rows) =>
        new(
            KeepWatching: MapRow(rows?.KeepWatching),
            FavoriteMovies: MapRow(rows?.FavoriteMovies),
            FavoriteSeries: MapRow(rows?.FavoriteSeries),
            ContinueWatchingMovies: MapRow(rows?.ContinueMovies),
            ContinueWatchingSeries: MapRow(rows?.ContinueSeries));

    /// <summary>Formats a rating as "X.X", or an empty string when no score is known.
    /// No star glyph: every adaptive display site (hero meta, poster chip) already
    /// renders its own star icon, and Android's chip is icon + plain score.</summary>
    public static string FormatRating(double? rating) =>
        rating is > 0
            ? string.Format(CultureInfo.InvariantCulture, "{0:F1}", rating.Value)
            : string.Empty;

    /// <summary>Builds the YouTube watch URL for a trailer key, or null when there is no trailer.</summary>
    public static string? BuildTrailerUrl(string? trailerKey) =>
        string.IsNullOrWhiteSpace(trailerKey)
            ? null
            : "https://www.youtube.com/watch?v=" + Uri.EscapeDataString(trailerKey);

    /// <summary>Parses a stored item key ("sourceId:nativeId"), or <see langword="default"/> when invalid.</summary>
    public static VodKey ParseVodKey(string? itemKey) =>
        VodKey.TryParse(itemKey, out var key) ? key : default;

    private static double ClampProgress(double progress) =>
        double.IsNaN(progress) ? 0 : Math.Clamp(progress, 0, 100);

    private static IReadOnlyList<HomeContentItem> MapRow(IReadOnlyList<HomeVodTile>? tiles)
    {
        if (tiles is null || tiles.Count == 0)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<HomeContentItem>(tiles.Count);
        foreach (var tile in tiles)
        {
            if (tile is null)
            {
                continue;
            }

            var item = ToContentItem(tile);
            var dedupeKey = tile.ItemKey ?? item.ItemKey.Value;
            if (!seen.Add(dedupeKey))
            {
                continue;
            }

            result.Add(item);
        }

        return result;
    }
}
