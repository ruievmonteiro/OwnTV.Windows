using OwnTV.Core.Domain;

namespace OwnTV.Core.Ports;

/// <summary>TMDB Trending feed plus the detail enrichment used for the final Home showcase.</summary>
public interface ITmdbTrendingClient
{
    /// <summary>True when a TMDB API key is configured.</summary>
    Task<bool> IsConfiguredAsync(CancellationToken ct = default);

    /// <summary>One page of TMDB's daily Trending feed for movies or TV, ranked in feed order.</summary>
    Task<IReadOnlyList<TrendingCandidate>> TrendingAsync(
        VodKind kind,
        int page,
        CancellationToken ct = default);

    /// <summary>Poster/backdrop/overview/rating/trailer for one TMDB id, or null on failure.</summary>
    Task<VodMetadata?> DetailsAsync(
        int tmdbId,
        VodKind kind,
        CancellationToken ct = default);
}

/// <summary>Local persistence of Trending snapshots, one per IPTV source.</summary>
public interface ITrendingStore
{
    Task<TrendingSnapshot?> GetAsync(long sourceId, CancellationToken ct = default);

    Task SaveAsync(TrendingSnapshot snapshot, CancellationToken ct = default);
}
