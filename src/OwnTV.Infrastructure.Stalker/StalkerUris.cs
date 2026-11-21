namespace OwnTV.Infrastructure.Stalker;

/// <summary>Builds Stalker API URLs. Vendor-specific stream endpoints use a template.</summary>
public static class StalkerUris
{
    /// <summary>
    /// Creates a GET request carrying the MAC address in the cookie, as expected by
    /// Stalker middleware (the token alone is not enough on most portals).
    /// </summary>
    public static HttpRequestMessage CreateGetRequest(string uri, string? mac)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (!string.IsNullOrWhiteSpace(mac))
        {
            request.Headers.TryAddWithoutValidation("Cookie", $"mac={mac.Trim()}; stb_lang=en;");
        }

        return request;
    }

    public static string BuildApiBase(string portalUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portalUrl);

        var baseUrl = portalUrl.Trim().TrimEnd('/');
        return baseUrl.EndsWith("/server/api", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : string.Concat(baseUrl, "/server/api");
    }

    public static string BuildEpgUri(string portalUrl, string channelId, string period, string? token) =>
        BuildActionUri(portalUrl, "get_epg_info",
            ("period", period),
            ("channel_id", channelId),
            ("token", token));

    public static string BuildChannelsUri(string portalUrl, string? token) =>
        BuildActionUri(portalUrl, "get_all_channels", ("token", token));

    public static string BuildStreamUri(
        string portalUrl,
        string channelId,
        string? token,
        string streamTemplate)
    {
        var baseUrl = BuildApiBase(portalUrl);
        var id = Uri.EscapeDataString(channelId);
        var accessToken = Uri.EscapeDataString(token ?? string.Empty);

        if (string.IsNullOrWhiteSpace(streamTemplate))
        {
            return string.Concat(
                baseUrl, "/?action=get_stream&channel_id=", id,
                string.IsNullOrEmpty(accessToken) ? string.Empty : "&token=" + accessToken);
        }

        if (!streamTemplate.Contains("{id}", StringComparison.Ordinal))
        {
            throw new ArgumentException("Stream template must contain the {id} placeholder.", nameof(streamTemplate));
        }

        return streamTemplate
            .Replace("{portal}", baseUrl, StringComparison.Ordinal)
            .Replace("{id}", id, StringComparison.Ordinal)
            .Replace("{token}", accessToken, StringComparison.Ordinal);
    }

    private static string BuildActionUri(string portalUrl, string action, params (string Name, string? Value)[] parameters)
    {
        var uri = string.Concat(BuildApiBase(portalUrl), "/?action=", Uri.EscapeDataString(action));
        foreach (var (name, value) in parameters)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            uri = string.Concat(uri, "&", name, "=", Uri.EscapeDataString(value));
        }

        return uri;
    }
}
