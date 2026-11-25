using OwnTV.Core.Domain;

namespace OwnTV.Application.Ports;

/// <summary>Final URL and headers handed to the player for one channel.</summary>
public sealed record ResolvedPlayback(string Url, string? UserAgent, string? Referer);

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
    Task<ResolvedPlayback> ResolveAsync(string streamUrl, CancellationToken ct = default);
}
