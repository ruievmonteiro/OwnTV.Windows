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
        var userAgent = string.IsNullOrWhiteSpace(_options.UserAgent)
            ? "Mozilla/5.0 (QtEmbedded; U; Linux; C) AppleWebKit/533.3 (KHTML, like Gecko) MAG250 stbapp ver: 2 rev: 250 Safari/533.3"
            : _options.UserAgent.Trim();
        request.Headers.TryAddWithoutValidation("X-User-Agent", "Model: " + MagModel(userAgent) + "; Link: WiFi");
        request.Headers.TryAddWithoutValidation(
            "Referer",
            string.IsNullOrWhiteSpace(_options.Referer)
                ? StalkerUris.BuildReferer(_options.PortalUrl!)
                : _options.Referer.Trim());
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Preserve Retry-After to the point that decides a retry (playback resolution);
            // EnsureSuccessStatusCode would drop it.
            throw new StalkerHttpException(
                response.StatusCode, response.Headers.RetryAfter?.Delta);
        }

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

            var apiBase = new Uri(StalkerUris.BuildHandshakeUri(_options.PortalUrl!)).GetLeftPart(UriPartial.Path);
            var serialNumber = _options.SerialNumber?.Trim();
            var deviceId = _options.DeviceId?.Trim();
            var deviceId2 = _options.DeviceId2?.Trim();
            var signature = _options.Signature?.Trim();
            var hasAnyIdentity =
                !string.IsNullOrWhiteSpace(serialNumber) ||
                !string.IsNullOrWhiteSpace(deviceId) ||
                !string.IsNullOrWhiteSpace(deviceId2) ||
                !string.IsNullOrWhiteSpace(signature);

            var login = _options.Login?.Trim();
            if (!string.IsNullOrWhiteSpace(login))
            {
                var authUri = StalkerUris.BuildDoAuthUri(
                    apiBase,
                    login,
                    _options.Password ?? string.Empty,
                    deviceId,
                    deviceId2);
                var authBody = await GetBodyAsync(authUri, token, ct).ConfigureAwait(false);
                if (!IsDoAuthAccepted(authBody))
                {
                    throw new InvalidOperationException("Portal login rejected - check the username and password.");
                }
            }

            var profileUri = StalkerUris.BuildProfileUri(
                apiBase,
                serialNumber,
                deviceId,
                deviceId2,
                signature,
                hasAnyIdentity);
            _ = await GetBodyAsync(profileUri, token, ct).ConfigureAwait(false);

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

    private static bool IsDoAuthAccepted(string body)
    {
        if (IsAuthFailure(body))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("js", out var js) && js.ValueKind == JsonValueKind.False)
            {
                return false;
            }
        }
        catch (JsonException)
        {
            // Some portals answer plain text for do_auth; anything but an explicit false is accepted.
        }

        return true;
    }

    private static string MagModel(string userAgent)
    {
        string[] knownModels =
        [
            "MAG522", "MAG520", "MAG425", "MAG424", "MAG420", "MAG352", "MAG351", "MAG349",
            "MAG345", "MAG322", "MAG315", "MAG295", "MAG275", "MAG270", "MAG254", "MAG250", "MAG245", "MAG200",
        ];
        foreach (var model in knownModels)
        {
            if (userAgent.Contains(model, StringComparison.OrdinalIgnoreCase))
            {
                return model;
            }
        }

        return "MAG200";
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
