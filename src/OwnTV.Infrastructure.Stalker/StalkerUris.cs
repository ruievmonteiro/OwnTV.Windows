using System.Globalization;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>
/// Builds Stalker middleware URLs. Portals expose the API at
/// <c>/server/load.php</c> with <c>type</c>, <c>action</c> and
/// <c>JsHttpRequest=1-xml</c>; the <c>/c</c> suffix in a portal URL is only the UI.
/// </summary>
public static class StalkerUris
{
    /// <summary>Returns the origin (and optional sub-path) before /c, /server or /stalker_portal.</summary>
    public static string BuildApiBase(string portalUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portalUrl);

        var url = portalUrl.Trim().TrimEnd('/');
        foreach (var suffix in new[] { "/c", "/server", "/stalker_portal" })
        {
            if (url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                url = url[..^suffix.Length].TrimEnd('/');
            }
        }

        return url;
    }

    public static string BuildReferer(string portalUrl) =>
        string.Concat(BuildApiBase(portalUrl), "/c/index.html");

    public static string BuildHandshakeUri(string portalUrl) =>
        BuildLoadUri(portalUrl, "stb", "handshake");

    public static string BuildDoAuthUri(
        string apiBase,
        string login,
        string password,
        string? deviceId,
        string? deviceId2) =>
        string.Concat(
            apiBase,
            "?type=stb&action=do_auth",
            "&login=", Uri.EscapeDataString(login),
            "&password=", Uri.EscapeDataString(password),
            "&device_id=", Uri.EscapeDataString(deviceId ?? string.Empty),
            "&device_id2=", Uri.EscapeDataString(deviceId2 ?? string.Empty),
            "&JsHttpRequest=1-xml");

    public static string BuildChannelsUri(string portalUrl) =>
        BuildLoadUri(portalUrl, "itv", "get_all_channels");

    public static string BuildGenresUri(string portalUrl) =>
        BuildLoadUri(portalUrl, "itv", "get_genres");

    public static string BuildEpgUri(
        string portalUrl,
        string channelId,
        string? period,
        string? token = null) =>
        BuildLoadUri(portalUrl, "itv", "get_epg_info",
            ("channel_id", channelId), ("period", period), ("token", token));

    /// <summary>
    /// Requests the whole guide in one call. Stalker's <c>period</c> is a number of hours;
    /// the response is keyed by channel id. Classic portals ignore <c>channel_id</c> here.
    /// When <paramref name="hours"/> is null, the period is omitted so the portal decides.
    /// </summary>
    public static string BuildBulkEpgUri(
        string portalUrl,
        int? hours,
        string? token = null) =>
        BuildLoadUri(portalUrl, "itv", "get_epg_info",
            ("period", hours?.ToString(CultureInfo.InvariantCulture)), ("token", token));

    public static string BuildStreamUri(string portalUrl, string cmd) =>
        BuildLoadUri(portalUrl, "itv", "create_link", ("cmd", cmd));

    // Play-command prefixes minted by create_link — everything after them is the playable URL (Core).
    private static readonly string[] CmdPrefixes = ["ffmpeg ", "ffrt2 ", "ffrt3 ", "ffrt ", "auto "];

    /// <summary>Port of the Core <c>stripCmdPrefix</c>: removes a play-command prefix, if present.</summary>
    public static string StripCmdPrefix(string cmd)
    {
        var trimmed = cmd.Trim();
        foreach (var prefix in CmdPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[prefix.Length..].Trim();
            }
        }

        return trimmed;
    }

    /// <summary>
    /// Port of the Core <c>isDirectPlayUrl</c>: many portals embed the full playable URL right in
    /// the channel cmd — play it as-is. Only a placeholder cmd (localhost, or no query and no dot in
    /// the path) needs create_link. Callers must not apply this to series episodes (their cmd is
    /// shared by every episode and always goes through create_link).
    /// </summary>
    public static bool IsDirectPlayUrl(string strippedCmd)
    {
        if (!Uri.TryCreate(strippedCmd, UriKind.Absolute, out var url) ||
            (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        if (url.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            url.Host == "127.0.0.1")
        {
            return false;
        }

        // A real host + a stream/query is a ready-to-play URL.
        return url.Query.Length > 1 || url.AbsolutePath.Contains('.');
    }

    /// <summary>Account details used by the source test (status, expiry and device ceiling).</summary>
    public static string BuildProfileUri(
        string apiBase,
        string? serialNumber,
        string? deviceId,
        string? deviceId2,
        string? signature,
        bool hasAnyIdentity) =>
        string.Concat(
            apiBase,
            "?type=stb&action=get_profile&hd=1",
            "&auth_second_step=", hasAnyIdentity ? "1" : "0",
            string.IsNullOrWhiteSpace(serialNumber) ? string.Empty : "&sn=" + Uri.EscapeDataString(serialNumber.Trim()),
            string.IsNullOrWhiteSpace(deviceId) ? string.Empty : "&device_id=" + Uri.EscapeDataString(deviceId.Trim()),
            string.IsNullOrWhiteSpace(deviceId2) ? string.Empty : "&device_id2=" + Uri.EscapeDataString(deviceId2.Trim()),
            string.IsNullOrWhiteSpace(signature) ? string.Empty : "&signature=" + Uri.EscapeDataString(signature.Trim()),
            "&JsHttpRequest=1-xml");

    public static string BuildAccountInfoUri(string portalUrl) =>
        BuildLoadUri(portalUrl, "account", "account_info");

    /// <summary>Both sections expose categories through <c>get_categories</c>, as in the mobile core.</summary>
    public static string BuildVodCategoriesUri(string portalUrl, bool series) =>
        BuildLoadUri(portalUrl, VodType(series), "get_categories");

    public static string BuildVodListUri(string portalUrl, bool series, string categoryId) =>
        BuildVodListUri(portalUrl, series, categoryId, 1);

    /// <summary>
    /// `get_ordered_list` is the paged VOD endpoint used by the mobile core. Some portals also
    /// accept the legacy `get_vod`, but it can return an empty catalogue — always page here.
    /// </summary>
    public static string BuildVodListUri(string portalUrl, bool series, string categoryId, int page) =>
        BuildLoadUri(portalUrl, VodType(series), "get_ordered_list",
            ("category", categoryId),
            ("sortby", "added"),
            ("p", page.ToString(CultureInfo.InvariantCulture)));

    public static string BuildVodInfoUri(string portalUrl, bool series, string id) =>
        BuildLoadUri(portalUrl, VodType(series), series ? "get_series_info" : "get_vod_info",
            (series ? "series_id" : "vod_id", id));

    /// <summary>
    /// The film file lookup used at play time (Core 1.0.73): the film's files as a MAG box asks
    /// for them. Season/episode 0 select the film itself.
    /// </summary>
    public static string BuildVodFileListUri(string portalUrl, string movieId) =>
        BuildLoadUri(portalUrl, "vod", "get_ordered_list",
            ("movie_id", movieId),
            ("season_id", "0"),
            ("episode_id", "0"),
            ("p", "1"));

    /// <summary>
    /// The VOD create_link. When <paramref name="episode"/> is given (series episodes only), the
    /// episode number is minted into the URL as <c>series=&lt;ep&gt;</c>, as a MAG box does (Core
    /// 1.0.73): some portals pick the episode by that number alone and ignore the file cmd.
    /// </summary>
    public static string BuildVodStreamUri(string portalUrl, bool series, string cmd, int? episode = null) =>
        BuildLoadUri(portalUrl, VodType(series), "create_link",
            ("cmd", cmd),
            ("series", episode?.ToString(CultureInfo.InvariantCulture)));

    private static string VodType(bool series) => series ? "series" : "vod";

    private static string BuildLoadUri(
        string portalUrl,
        string type,
        string action,
        params (string Name, string? Value)[] parameters)
    {
        var uri = string.Concat(
            BuildApiBase(portalUrl), "/server/load.php?type=", Uri.EscapeDataString(type),
            "&action=", Uri.EscapeDataString(action), "&JsHttpRequest=1-xml");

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
