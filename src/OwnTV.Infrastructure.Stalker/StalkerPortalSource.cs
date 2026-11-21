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

    public StalkerPortalSource(StalkerEpgOptions options, HttpClient? httpClient = null)
    {
        _client = new StalkerPortalClient(options, httpClient);
    }

    public string PortalUrl => _client.PortalUrl;

    public async Task<IReadOnlyList<StalkerChannel>> ListChannelsAsync(CancellationToken ct = default)
    {
        var body = await _client.GetStringAsync(StalkerUris.BuildChannelsUri(_client.PortalUrl), ct)
            .ConfigureAwait(false);
        return StalkerChannelParser.Parse(body, _client.ChannelIds);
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

        var body = await _client.GetStringAsync(StalkerUris.BuildStreamUri(_client.PortalUrl, cmd), ct)
            .ConfigureAwait(false);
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
