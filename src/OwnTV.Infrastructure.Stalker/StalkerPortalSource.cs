using System.Text.Json;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>Live channel list and stream resolution for a Stalker portal.</summary>
public sealed class StalkerPortalSource : IStalkerPortalSource
{
    private readonly StalkerEpgOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public StalkerPortalSource(StalkerEpgOptions options, HttpClient? httpClient = null)
    {
        _options = options;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _ownsClient = httpClient is null;
    }

    public string PortalUrl => _options.PortalUrl ?? string.Empty;

    public async Task<IReadOnlyList<StalkerChannel>> ListChannelsAsync(CancellationToken ct = default)
    {
        EnsureConfigured();

        var uri = StalkerUris.BuildChannelsUri(_options.PortalUrl!, _options.Token);
        using var request = StalkerUris.CreateGetRequest(uri, _options.Mac);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var reverseMap = _options.ChannelIds
            .GroupBy(pair => pair.Value, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Key, StringComparer.Ordinal);

        return StalkerChannelParser.Parse(payload)
            .Select(channel => channel with
            {
                EpgKey = reverseMap.GetValueOrDefault(channel.Id, channel.Id)
            })
            .ToArray();
    }

    public async Task<string> ResolveStreamUrlAsync(string channelId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        EnsureConfigured();

        var uri = StalkerUris.BuildStreamUri(
            _options.PortalUrl!, channelId, _options.Token, _options.StreamTemplate);
        using var request = StalkerUris.CreateGetRequest(uri, _options.Mac);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (body.TrimStart().StartsWith('{'))
        {
            var embedded = ReadEmbeddedUrl(body);
            if (embedded is not null)
            {
                return embedded;
            }
        }

        var final = response.RequestMessage?.RequestUri?.ToString();
        if (string.IsNullOrWhiteSpace(final))
        {
            throw new InvalidDataException("The Stalker portal did not return a stream URL.");
        }

        return final;
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }

    private void EnsureConfigured()
    {
        if (!_options.IsConfigured)
        {
            throw new InvalidOperationException("Stalker portal URL is not configured.");
        }
    }

    private static string? ReadEmbeddedUrl(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in new[] { "url", "link", "stream", "playback" })
        {
            if (root.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text.Trim();
                }
            }
        }

        return null;
    }
}
