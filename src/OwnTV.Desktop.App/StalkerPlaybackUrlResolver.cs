using OwnTV.Application.Ports;
using OwnTV.Core.Playback;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Stalker;

namespace OwnTV.Desktop.App;

/// <summary>
/// Turns stable <c>stalker:{channelId}</c> catalog references into playable URLs.
/// Portal URLs carry a single-use token, so <c>create_link</c> runs on every play.
/// Each channel is resolved against the portal of its own source, so catalogs
/// imported from multiple providers keep working after the EPG portal changes.
/// </summary>
public sealed class StalkerPlaybackUrlResolver : IPlaybackUrlResolver, IDisposable
{
    private const string Prefix = "stalker:";

    private readonly ISourceRepository _sources;
    private readonly EpgSettings _settings;
    private readonly Func<string, string?>? _macForPortal;
    private readonly Dictionary<string, IStalkerPortalSource> _portals = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public StalkerPlaybackUrlResolver(
        ISourceRepository sources,
        EpgSettings settings,
        Func<string, string?>? macForPortal = null)
    {
        _sources = sources;
        _settings = settings;
        _macForPortal = macForPortal;
    }

    public async Task<ResolvedPlayback> ResolveAsync(
        OwnTV.Core.Domain.Channel channel,
        CancellationToken ct = default)
    {
        var stored = channel.StreamUrl;
        if (!stored.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            // Plain catalog URL: the source's UA/Referer apply, with the channel's own headers
            // (and its own Referer, when declared) winning — as in Core's LiveTuner.
            var source = await _sources.GetAsync(channel.Id.SourceId, ct).ConfigureAwait(false);
            return new ResolvedPlayback(
                stored,
                source?.UserAgent,
                source?.Referer,
                StreamHeaders.HeadersWithReferer(channel.HttpHeaders, source?.Referer));
        }

        var separator = stored.IndexOf('\n');
        var channelId = separator < 0
            ? stored[Prefix.Length..]
            : stored[Prefix.Length..separator];
        var cmd = separator < 0 ? string.Empty : stored[(separator + 1)..];

        var portalUrl = await ResolvePortalUrlAsync(channel.Id.SourceId, ct).ConfigureAwait(false);
        var portal = GetPortal(portalUrl);
        var url = await portal.ResolveStreamUrlAsync(channelId, cmd, ct).ConfigureAwait(false);

        return new ResolvedPlayback(
            url,
            "OwnTV/1.0",
            string.IsNullOrWhiteSpace(portal.PortalUrl) ? null : StalkerUris.BuildReferer(portal.PortalUrl),
            channel.HttpHeaders);
    }

    private async Task<string?> ResolvePortalUrlAsync(long sourceId, CancellationToken ct)
    {
        var source = await _sources.GetAsync(sourceId, ct).ConfigureAwait(false);
        if (source is not null &&
            !string.IsNullOrWhiteSpace(source.Url) &&
            string.Equals(source.Kind, "stalker", StringComparison.OrdinalIgnoreCase))
        {
            return source.Url;
        }

        return _settings.PortalUrl;
    }

    private IStalkerPortalSource GetPortal(string? portalUrl)
    {
        var url = string.IsNullOrWhiteSpace(portalUrl)
            ? _settings.PortalUrl
            : portalUrl;

        lock (_portals)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_portals.TryGetValue(url!, out var portal))
            {
                portal = new StalkerPortalSource(new StalkerEpgOptions(
                    url,
                    _settings.Token,
                    _settings.ChannelMap,
                    _settings.StreamTemplate,
                    _macForPortal?.Invoke(url!) ?? _settings.Mac));
                _portals.Add(url!, portal);
            }

            return portal;
        }
    }

    public void Dispose()
    {
        lock (_portals)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var portal in _portals.Values)
            {
                portal.Dispose();
            }

            _portals.Clear();
        }
    }
}
