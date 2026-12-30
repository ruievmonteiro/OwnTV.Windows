using OwnTV.Application.Ports;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Stalker;

namespace OwnTV.Desktop.App;

/// <summary>Turns a stored VOD stream reference into a one-use playable URL.</summary>
public sealed class VodPlaybackUrlResolver(IStalkerVodSource? stalker, string? portalUrl = null) : IVodPlaybackResolver
{
    private const string Prefix = "stalkervod:";

    public async Task<ResolvedPlayback> ResolveAsync(string streamUrl, CancellationToken ct = default, bool isEpisode = false, int? episodeNumber = null, string? movieId = null, string? httpHeaders = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamUrl);
        var value = streamUrl.Trim();
        if (!value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return new ResolvedPlayback(value, null, null, httpHeaders);
        }

        if (stalker is null)
        {
            throw new InvalidOperationException("Stalker VOD is not configured.");
        }

        var url = await stalker.ResolveStreamUrlAsync(value[Prefix.Length..], ct, isEpisode, episodeNumber, movieId).ConfigureAwait(false);
        var referer = string.IsNullOrWhiteSpace(portalUrl) ? null : StalkerUris.BuildReferer(portalUrl);
        return new ResolvedPlayback(url, "OwnTV/1.0", referer, httpHeaders);
    }
}
