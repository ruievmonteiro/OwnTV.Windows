namespace OwnTV.Player.Mpv;

/// <summary>
/// Per-load mpv stream options, ported from OwnTV_Core's <c>OwnTVPlayer.streamLavfOptionsFor</c>
/// and network-timeout rules. Every stream gets the plain FFmpeg reconnect set; live raw MPEG-TS
/// additionally gets <c>reconnect_at_eof</c> (plus the 458 one-session retry), which must never be
/// handed to HLS — EOF is the normal end of a finite playlist response there and would loop forever —
/// nor to VOD/catch-up, whose EOF is real and must end playback.
/// </summary>
public static class MpvStreamOptions
{
    public const string StreamReconnectOptions =
        "reconnect=1,reconnect_streamed=1,reconnect_delay_max=8,reconnect_on_http_error=5xx";

    public const string LiveTsReconnectOptions =
        "reconnect_at_eof=1,reconnect_on_http_error=[5xx,458],reconnect_max_retries=3";

    /// <summary>mpv's <c>network-timeout</c> for live; films keep the 60 s they always had.</summary>
    public const int LiveNetworkTimeoutSecs = 10;
    public const int VodNetworkTimeoutSecs = 60;

    public static string StreamLavfOptionsFor(string? url, bool live, bool hls) =>
        live && !hls && HasTsPath(url)
            ? $"{StreamReconnectOptions},{LiveTsReconnectOptions}"
            : StreamReconnectOptions;

    /// <summary>Effective HLS from the URL path alone (Windows keeps no learned-host lessons store).</summary>
    public static bool IsHlsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var path = url.Split('?', '#')[0];
        return path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the URL's path ends in <c>.ts</c>. Path only — a <c>.ts</c> in the host name or the
    /// query string says nothing about the transport.
    /// </summary>
    public static bool HasTsPath(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var noQuery = url.Split('?', '#')[0];
        var schemeEnd = noQuery.IndexOf("://", StringComparison.Ordinal);
        var path = schemeEnd >= 0 ? noQuery[(schemeEnd + 3)..] : noQuery;
        var slash = path.IndexOf('/');
        path = slash >= 0 ? path[slash..] : string.Empty;
        return path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase);
    }

    public static int NetworkTimeoutSecs(bool live) =>
        live ? LiveNetworkTimeoutSecs : VodNetworkTimeoutSecs;
}
