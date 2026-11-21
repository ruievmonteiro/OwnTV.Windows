using OwnTV.Application.Ports;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Stalker;

namespace OwnTV.Desktop.App;

/// <summary>
/// Turns stable <c>stalker:{channelId}</c> catalog references into playable URLs.
/// Portal URLs carry a single-use token, so <c>create_link</c> runs on every play.
/// </summary>
public sealed class StalkerPlaybackUrlResolver(IStalkerPortalSource portal) : IPlaybackUrlResolver
{
    private const string Prefix = "stalker:";

    public async Task<ResolvedPlayback> ResolveAsync(
        OwnTV.Core.Domain.Channel channel,
        CancellationToken ct = default)
    {
        var stored = channel.StreamUrl;
        if (!stored.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return new ResolvedPlayback(stored, null, null);
        }

        var separator = stored.IndexOf('\n');
        var channelId = separator < 0
            ? stored[Prefix.Length..]
            : stored[Prefix.Length..separator];
        var cmd = separator < 0 ? string.Empty : stored[(separator + 1)..];
        var url = await portal.ResolveStreamUrlAsync(channelId, cmd, ct).ConfigureAwait(false);

        return new ResolvedPlayback(
            url,
            "OwnTV/1.0",
            string.IsNullOrWhiteSpace(portal.PortalUrl) ? null : StalkerUris.BuildReferer(portal.PortalUrl));
    }
}
