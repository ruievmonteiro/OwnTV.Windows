using OwnTV.Core.Domain;

namespace OwnTV.Application.Ports;

/// <summary>Final URL and headers handed to the player for one channel.</summary>
public sealed record ResolvedPlayback(
    string Url,
    string? UserAgent,
    string? Referer,
    /// <summary>Per-item <c>Key: Value</c> headers carried by the catalog entry, if any.</summary>
    string? HttpHeaders = null);

/// <summary>
/// Resolves catalog references that are not directly playable (for example
/// <c>stalker:{channelId}</c>) just before playback. Plain URLs pass through.
/// </summary>
public interface IPlaybackUrlResolver
{
    Task<ResolvedPlayback> ResolveAsync(Channel channel, CancellationToken ct = default);
}

/// <summary>Resolves VOD stream references (plain URLs pass through).</summary>
public interface IVodPlaybackResolver
{
    /// <summary>
    /// Resolves one stored VOD reference. Series episodes (<paramref name="isEpisode"/>) skip the
    /// direct-play bypass and always resolve through the portal, as in the Core; an episode's
    /// number (<paramref name="episodeNumber"/> from its catalog record) selects the episode, and
    /// a film's native id (<paramref name="movieId"/>) enables the film file lookup.
    /// </summary>
    Task<ResolvedPlayback> ResolveAsync(string streamUrl, CancellationToken ct = default, bool isEpisode = false, int? episodeNumber = null, string? movieId = null, string? httpHeaders = null);
}
