using OwnTV.Application.Ports;
using OwnTV.Core.Ports;

namespace OwnTV.Desktop.App;

/// <summary>
/// Turns stable <c>stalker:{channelId}</c> catalog references into playable URLs.
/// Portal URLs are short-lived, so they are resolved at play time and cached briefly.
/// </summary>
public sealed class StalkerPlaybackUrlResolver(IStalkerPortalSource portal) : IPlaybackUrlResolver
{
    private const string Prefix = "stalker:";
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);
    private readonly object _gate = new();
    private readonly Dictionary<string, (string Url, DateTimeOffset Expires)> _cache =
        new(StringComparer.Ordinal);

    public async Task<ResolvedPlayback> ResolveAsync(
        OwnTV.Core.Domain.Channel channel,
        CancellationToken ct = default)
    {
        var stored = channel.StreamUrl;
        if (!stored.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return new ResolvedPlayback(stored, null, null);
        }

        var channelId = stored[Prefix.Length..];
        string url;
        lock (_gate)
        {
            if (_cache.TryGetValue(channelId, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            {
                url = cached.Url;
            }
            else
            {
                url = string.Empty;
            }
        }

        if (url.Length == 0)
        {
            url = await portal.ResolveStreamUrlAsync(channelId, ct).ConfigureAwait(false);
            lock (_gate)
            {
                _cache[channelId] = (url, DateTimeOffset.UtcNow.Add(CacheLifetime));
            }
        }

        return new ResolvedPlayback(url, "OwnTV/1.0", RefererFor(portal.PortalUrl));
    }

    private static string? RefererFor(string portalUrl) =>
        Uri.TryCreate(portalUrl, UriKind.Absolute, out var uri)
            ? string.Concat(uri.GetLeftPart(UriPartial.Authority), "/")
            : null;
}
