using OwnTV.Core.Domain;

namespace OwnTV.Desktop.App.Presentation;

/// <summary>Loading lifecycle of one Home section (hero carousel or content rows).</summary>
public enum HomeLoadingState
{
    Idle,
    Loading,
    Loaded,
    Error
}

/// <summary>Immutable presentation model for one hero carousel item.</summary>
public sealed record HomeHeroItem(
    string Eyebrow,
    string Title,
    string Metadata,
    string Synopsis,
    string? BackdropUrl,
    string? LogoUrl,
    string? TrailerKey,
    string? TrailerUrl,
    bool HasTrailer,
    bool Favorite,
    VodKind Kind,
    int TrendingRank,
    VodKey ItemKey,
    string RatingText = "");

/// <summary>Unified immutable presentation model for all Home content rows.</summary>
public sealed record HomeContentItem(
    VodKey ItemKey,
    string Name,
    string Subtitle,
    string? ImageUrl,
    double Progress,
    long ResumeSeconds,
    bool HasRating,
    string RatingText,
    bool Favorite,
    VodKind Kind,
    bool IsEpisode,
    int? SeasonNumber,
    int? EpisodeNumber);

/// <summary>Collection of all Home content rows.</summary>
public sealed record HomeContentRows(
    IReadOnlyList<HomeContentItem> KeepWatching,
    IReadOnlyList<HomeContentItem> FavoriteMovies,
    IReadOnlyList<HomeContentItem> FavoriteSeries,
    IReadOnlyList<HomeContentItem> ContinueWatchingMovies,
    IReadOnlyList<HomeContentItem> ContinueWatchingSeries);

/// <summary>Overall Home view state for loading/error handling.</summary>
public sealed record HomeViewState(
    HomeLoadingState HeroState,
    HomeLoadingState RowsState,
    string? ErrorMessage,
    IReadOnlyList<HomeHeroItem> Heroes,
    HomeContentRows? Rows,
    int ActiveHeroIndex);
