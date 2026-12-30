using System.Text.Json;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>
/// Stalker channel catalogue access. All requests go through
/// <see cref="StalkerPortalClient"/>, which owns the MAC handshake.
/// </summary>
public sealed class StalkerPortalSource : IStalkerPortalSource, IDisposable
{
    private readonly StalkerPortalClient _client;
    private readonly Func<TimeSpan, CancellationToken, Task>? _playbackDelay;

    public StalkerPortalSource(
        StalkerEpgOptions options,
        HttpClient? httpClient = null,
        Func<TimeSpan, CancellationToken, Task>? playbackDelay = null)
    {
        _client = new StalkerPortalClient(options, httpClient);
        _playbackDelay = playbackDelay;
    }

    public string PortalUrl => _client.PortalUrl;

    public async Task<IReadOnlyList<StalkerChannel>> ListChannelsAsync(CancellationToken ct = default)
    {
        var genres = await LoadGenresAsync(ct).ConfigureAwait(false);
        var body = await _client.GetStringAsync(StalkerUris.BuildChannelsUri(_client.PortalUrl), ct)
            .ConfigureAwait(false);
        return StalkerChannelParser.Parse(body, _client.ChannelIds, genres);
    }

    /// <summary>
    /// Genre titles are the portal's category names. Some portals omit or reject
    /// <c>get_genres</c>, so channel import must still succeed with its inline fallback.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> LoadGenresAsync(CancellationToken ct)
    {
        try
        {
            var body = await _client
                .GetStringAsync(StalkerUris.BuildGenresUri(_client.PortalUrl), ct)
                .ConfigureAwait(false);
            return StalkerChannelParser.ParseGenres(body);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    public async Task<string> ResolveStreamUrlAsync(
        string channelId,
        string cmd,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cmd))
        {
            throw new InvalidOperationException("O canal Stalker não tem um comando de stream.");
        }

        // Direct-play portals embed the final URL in the cmd: play it as-is, no create_link (Core).
        var direct = StalkerUris.StripCmdPrefix(cmd);
        if (StalkerUris.IsDirectPlayUrl(direct))
        {
            return direct;
        }

        var body = await StalkerPlaybackRetry.RunAsync(
            () => _client.GetStringAsync(StalkerUris.BuildStreamUri(_client.PortalUrl, cmd), ct),
            _playbackDelay, ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(body);
        var js = document.RootElement.GetProperty("js");
        var resolved = js.TryGetProperty("cmd", out var value) ? value.GetString() : null;
        var error = js.TryGetProperty("error", out var err) ? err.GetString() : null;

        if (string.IsNullOrWhiteSpace(resolved) ||
            (!string.IsNullOrWhiteSpace(error) &&
             !error.Equals("ok", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(error) ? "O portal não devolveu um stream." : error);
        }

        var index = resolved.IndexOf("ffmpeg ", StringComparison.OrdinalIgnoreCase);
        return (index >= 0 ? resolved[(index + 7)..] : resolved).Trim();
    }

    public void Dispose() => _client.Dispose();
}
