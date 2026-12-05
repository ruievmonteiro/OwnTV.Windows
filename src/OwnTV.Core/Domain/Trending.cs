namespace OwnTV.Core.Domain;

/// <summary>Publication state of the persisted Trending snapshot for one IPTV source.</summary>
public enum TrendingSnapshotStatus
{
    NeverBuilt = 0,
    Ready = 1,
    BelowThreshold = 2
}

/// <summary>
/// One ranked result from TMDB's daily Trending feed. Carries only the fields needed for local
/// provider matching and the Home showcase; full details/trailers are fetched later for the
/// final provider-playable matches.
/// </summary>
public sealed record TrendingCandidate(
    int TmdbId,
    VodKind Kind,
    string Title,
    string? OriginalTitle,
    int? Year,
    string? Overview,
    string? PosterUrl,
    string? BackdropUrl,
    double? Rating,
    double Popularity,
    int Rank);

/// <summary>One provider-playable item persisted in a Trending snapshot.</summary>
public sealed record TrendingItem(
    int Position,
    VodKind Kind,
    string ItemKey,
    int TmdbId,
    string Title,
    int? Year,
    string? PosterUrl,
    string? BackdropUrl,
    string? Overview,
    double? Rating,
    string? TrailerKey,
    string? LogoUrl = null,
    int TrendingRank = 0);

/// <summary>Persisted result of the most recent completed Trending refresh for one source.</summary>
public sealed record TrendingSnapshot(
    long SourceId,
    TrendingSnapshotStatus Status,
    string Language,
    long RefreshedAtMs,
    long CandidateFetchedAtMs,
    long NextRefreshAtMs,
    IReadOnlyList<TrendingItem> Items);
