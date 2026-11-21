using System.Text.Json;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>
/// Shared HTTP access to a Stalker portal. The MAC identifies the device; a
/// handshake converts it into a short-lived token that is sent on every call.
/// </summary>
public sealed class StalkerPortalClient : IDisposable
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(30);

    private readonly StalkerEpgOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public StalkerPortalClient(StalkerEpgOptions options, HttpClient? httpClient = null)
    {
        _options = options;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _ownsClient = httpClient is null;
    }

    public string PortalUrl => _options.PortalUrl ?? string.Empty;

    public IReadOnlyDictionary<string, string> ChannelIds => _options.ChannelIds;

    public async Task<string> GetStringAsync(string uri, CancellationToken ct = default)
    {
        EnsureConfigured();
        var token = await EnsureTokenAsync(ct).ConfigureAwait(false);
        var body = await GetBodyAsync(uri, token, ct).ConfigureAwait(false);

        if (!IsAuthFailure(body))
        {
            return body;
        }

        InvalidateToken();
        token = await EnsureTokenAsync(ct).ConfigureAwait(false);
        body = await GetBodyAsync(uri, token, ct).ConfigureAwait(false);
        return IsAuthFailure(body)
            ? throw new InvalidOperationException("O portal Stalker recusou as credenciais (MAC).")
            : body;
    }

    private async Task<string> GetBodyAsync(string uri, string? token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        var cookie = string.IsNullOrWhiteSpace(_options.Mac)
            ? "stb_lang=en; timezone=Europe/London"
            : string.Concat("mac=", _options.Mac.Trim(), "; stb_lang=en; timezone=Europe/London");
        if (!string.IsNullOrWhiteSpace(token))
        {
            cookie = string.Concat(cookie, "; token=", token);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }

        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("X-User-Agent", "Model: MAG250; Link: WiFi");
        request.Headers.TryAddWithoutValidation("Referer", StalkerUris.BuildReferer(_options.PortalUrl!));
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (QtEmbedded; U; Linux; C)");

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task<string?> EnsureTokenAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_options.Token))
        {
            return _options.Token.Trim();
        }

        if (_token is not null && DateTimeOffset.UtcNow < _tokenExpires)
        {
            return _token;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _tokenExpires)
            {
                return _token;
            }

            var body = await GetBodyAsync(StalkerUris.BuildHandshakeUri(_options.PortalUrl!), null, ct)
                .ConfigureAwait(false);
            if (IsAuthFailure(body))
            {
                throw new InvalidOperationException("O portal Stalker recusou o MAC.");
            }

            using var document = JsonDocument.Parse(body);
            var token = document.RootElement
                .GetProperty("js")
                .GetProperty("token")
                .GetString();
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException("O portal Stalker não devolveu um token.");
            }

            _token = token;
            _tokenExpires = DateTimeOffset.UtcNow.Add(TokenLifetime);
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void InvalidateToken()
    {
        _token = null;
        _tokenExpires = DateTimeOffset.MinValue;
    }

    private void EnsureConfigured()
    {
        if (!_options.IsConfigured)
        {
            throw new InvalidOperationException("Stalker portal URL is not configured.");
        }
    }

    private static bool IsAuthFailure(string body) =>
        string.IsNullOrWhiteSpace(body) ||
        body.Contains("Access Denied", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("not authorized", StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        _gate.Dispose();
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }
}
