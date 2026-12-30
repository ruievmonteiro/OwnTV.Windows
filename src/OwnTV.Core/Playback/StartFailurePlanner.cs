using System.Text;
using System.Text.RegularExpressions;

namespace OwnTV.Core.Playback;

/// <summary>One rung of Core's start-failure ladder (<c>StartFailureLadder.Rung</c> plus the
/// decoder rescues and UA retry that <c>OwnTVPlayer</c> decided inline after it).</summary>
public enum StartFailureRung
{
    /// <summary>The live channel's other format (<c>.ts</c> ⇄ <c>.m3u8</c>), or a catch-up asked
    /// for as <c>.m3u8</c> going back to <c>.ts</c> (Flussonic archive form when recognised).</summary>
    AltFormat,

    /// <summary>The catch-up archive's <c>timeshift.php</c> query form.</summary>
    CatchupPhp,

    /// <summary>The same request again, after a backoff.</summary>
    AutoRetry,

    /// <summary>One pass with the demuxer's error tolerance on.</summary>
    TolerantDemux,

    /// <summary>Software decoding (Core's software rescue; the Android copy rescue has no
    /// Windows counterpart and stays out).</summary>
    SoftwareDecoder,

    /// <summary>One retry under the neutral fallback User-Agent (401/403 only).</summary>
    UaRetry,

    /// <summary>Windows-only existing last rung: shrink the live cache so a stuck readahead
    /// cannot hold the first frame. Kept after the Core rungs.</summary>
    ReducedBuffers,
}

/// <summary>
/// How mpv's last HTTP status should be treated when deciding whether to repeat a request
/// (Core <c>OwnTVPlayer.HttpRefusal</c>).
/// </summary>
public enum HttpRefusalKind
{
    /// <summary>Not an HTTP refusal (network, decoder, 5xx, or no status at all).</summary>
    None,

    /// <summary>The server will not serve this request, and asking again identically cannot
    /// change that (4xx other than the busy set).</summary>
    Hard,

    /// <summary>The server is busy, not refusing: 408, 429, and the Xtream one-session
    /// statuses (458/460/407). The identical request is worth repeating after a backoff.</summary>
    Busy,
}

/// <summary>Snapshot of one item's start-failure ladder state (Core <c>StartFailureLadder.Input</c>
/// plus the gates <c>OwnTVPlayer</c> applied around the pure ladder).</summary>
/// <param name="Live">Effective live: a catch-up archive counts as non-live, as in Core.</param>
/// <param name="IsArchive">Catch-up/timeshift archive item.</param>
/// <param name="HasUrl">A URL is loaded for this item.</param>
/// <param name="LocalFailure">The mapped engine error is a local open/format failure
/// (the pre-existing Windows gate for the decode/buffer rungs).</param>
/// <param name="HttpStatus">Last HTTP status seen in mpv's log for this attempt, if any.</param>
/// <param name="UserAgentExplicit">The user/source configured a User-Agent; it is never overridden.</param>
/// <param name="HostBlocksDefaultUa">This host is already known to refuse the default User-Agent.</param>
public sealed record StartFailureState(
    bool Live,
    bool IsArchive,
    bool HasUrl,
    int AutoRetries,
    int MaxRetries,
    bool TriedAltFormat,
    bool TriedCatchupPhp,
    bool TriedTolerantDemux,
    bool TriedSoftwareDecoder,
    bool TriedUaRetry,
    bool TriedReducedBuffers,
    bool LocalFailure,
    int? HttpStatus,
    bool UserAgentExplicit,
    bool HostBlocksDefaultUa);

/// <summary>The rung to take now. <see cref="AutoRetriesAfter"/> is the item's retry counter
/// once the rung is taken (ALT_FORMAT/CATCHUP_PHP reset it, as in Core).</summary>
public sealed record StartFailureDecision(StartFailureRung Rung, long DelayMs, int AutoRetriesAfter);

/// <summary>
/// The start-failure ladder decisions, ported from Core 1.0.73: <c>StartFailureLadder.next</c>
/// (ALT_FORMAT → CATCHUP_PHP → AUTO_RETRY → TOLERANT_DEMUX) followed by the rescue rungs
/// <c>OwnTVPlayer</c> decided inline (software decode, then the bounded UA retry), with the
/// pre-existing Windows ReducedBuffers rung kept last. Pure: callers own the item state,
/// the actual reloads, delays and generation guards.
/// </summary>
public static class StartFailurePlanner
{
    /// <summary>Core <c>MAX_AUTO_RETRIES</c>: silent retries for live before the error UI.</summary>
    public const int LiveMaxRetries = 3;

    /// <summary>Core <c>maxRetries()</c> for non-live content.</summary>
    public const int VodMaxRetries = 2;

    /// <summary>Core <c>HARD_REFUSAL_MAX_RETRIES</c>: identical repeats allowed after a hard
    /// refusal — one, so the fallbacks that change the request still get their turn.</summary>
    public const int HardRefusalMaxRetries = 1;

    /// <summary>Core <c>FALLBACK_RETRY_DELAY_MS</c>: the spinner beat before a URL/UA variant.</summary>
    public const long FallbackDelayMs = 300;

    /// <summary>Neutral identity for the UA rung and for hosts known to block the default
    /// (Core <c>HttpClient.FALLBACK_USER_AGENT</c>).</summary>
    public const string FallbackUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36";

    public static int MaxRetriesFor(bool live) => live ? LiveMaxRetries : VodMaxRetries;

    /// <summary>Core exponential backoff: 1 s, 2 s, 4 s for attempts 1..3.</summary>
    public static long BackoffMs(int attempt) =>
        1000L << Math.Clamp(attempt - 1, 0, 5);

    /// <summary>Xtream one-session statuses (Core <c>LiveStreamQuirks.isSessionLimit</c>;
    /// 407 is <c>HTTP_PROXY_AUTH</c> there).</summary>
    public static bool IsSessionLimit(int code) => code is 407 or 458 or 460;

    /// <summary>Core <c>httpRefusalKind</c>: only a 4xx in mpv's error line counts; 408/429 and
    /// the session-limit statuses are busy, every other 4xx is hard. 5xx is no refusal.</summary>
    public static HttpRefusalKind ClassifyRefusal(int? code)
    {
        if (code is not { } c || c < 400 || c > 499)
        {
            return HttpRefusalKind.None;
        }

        return c == 408 || c == 429 || IsSessionLimit(c)
            ? HttpRefusalKind.Busy
            : HttpRefusalKind.Hard;
    }

    public static bool IsHardRefusal(int? code) => ClassifyRefusal(code) == HttpRefusalKind.Hard;

    public static bool IsSessionLimitRefusal(int? code) => code is { } c && IsSessionLimit(c);

    /// <summary>Core <c>LiveStreamQuirks.isRequestRefusal</c>: statuses where the provider is
    /// refusing the <i>account/request</i>, so an invented sibling URL would only 404. Gates
    /// the format rungs.</summary>
    public static bool IsRequestRefusal(int? code) => code is { } c &&
        c is 401 or 402 or 403 or 429 or 503 or 509 || IsSessionLimitRefusal(code);

    private enum UsefulRung { TolerantDemux, SoftwareDecoder, UaRetry }

    /// <summary>Core <c>ladderRungUseful</c>: a hard refusal means the file was never delivered,
    /// so demux tolerance and decoder rescues cannot help; another User-Agent can turn a
    /// 401/403 round, never a 404/410. A non-live session-limit refusal rules every rung out.</summary>
    private static bool LadderRungUseful(UsefulRung rung, int? status, bool live)
    {
        if (!live && IsSessionLimitRefusal(status))
        {
            return false;
        }

        if (!IsHardRefusal(status))
        {
            return true;
        }

        return rung switch
        {
            UsefulRung.TolerantDemux or UsefulRung.SoftwareDecoder => false,
            UsefulRung.UaRetry => status is 401 or 403,
            _ => false,
        };
    }

    /// <summary>The next rung, or null when the ladder is spent and the engine surfaces its error.
    /// ALT_FORMAT/CATCHUP_PHP are taken only when the caller computed an untried sibling URL.</summary>
    public static StartFailureDecision? Next(StartFailureState s, string? altFormatUrl, string? catchupPhpUrl)
    {
        if (!s.HasUrl)
        {
            return null;
        }

        if (altFormatUrl is not null)
        {
            return new StartFailureDecision(StartFailureRung.AltFormat, FallbackDelayMs, 0);
        }

        if (catchupPhpUrl is not null)
        {
            return new StartFailureDecision(StartFailureRung.CatchupPhp, FallbackDelayMs, 0);
        }

        var capped = (IsHardRefusal(s.HttpStatus) || (!s.Live && IsSessionLimitRefusal(s.HttpStatus)))
            && s.AutoRetries >= HardRefusalMaxRetries;
        if (s.AutoRetries < s.MaxRetries && s.HasUrl && !capped)
        {
            var attempt = s.AutoRetries + 1;
            return new StartFailureDecision(StartFailureRung.AutoRetry, BackoffMs(attempt), attempt);
        }

        if (!s.TriedTolerantDemux && s.HasUrl && LadderRungUseful(UsefulRung.TolerantDemux, s.HttpStatus, s.Live))
        {
            return new StartFailureDecision(StartFailureRung.TolerantDemux, FallbackDelayMs, s.AutoRetries);
        }

        if (!s.TriedSoftwareDecoder && s.HasUrl && s.LocalFailure &&
            LadderRungUseful(UsefulRung.SoftwareDecoder, s.HttpStatus, s.Live))
        {
            return new StartFailureDecision(StartFailureRung.SoftwareDecoder, FallbackDelayMs, s.AutoRetries);
        }

        if (!s.TriedUaRetry && s.HasUrl && !s.UserAgentExplicit && !s.HostBlocksDefaultUa &&
            LadderRungUseful(UsefulRung.UaRetry, s.HttpStatus, s.Live))
        {
            return new StartFailureDecision(StartFailureRung.UaRetry, FallbackDelayMs, s.AutoRetries);
        }

        if (!s.TriedReducedBuffers && s.HasUrl && s.LocalFailure)
        {
            return new StartFailureDecision(StartFailureRung.ReducedBuffers, FallbackDelayMs, s.AutoRetries);
        }

        return null;
    }

    // --- URL forms (Core LiveStreamQuirks / CatchupUrl, pure string work) ---------------------

    /// <summary><c>host:port</c> of <paramref name="url"/>, lowercased; the whole URL when it
    /// cannot be parsed (still a stable key). Userinfo is stripped, so credentials embedded
    /// before <c>@</c> never reach a lesson key.</summary>
    public static string HostKey(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return string.Empty;
        }

        var afterScheme = url;
        var scheme = url.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            afterScheme = url[(scheme + 3)..];
        }

        var authority = afterScheme;
        var slash = authority.IndexOf('/');
        if (slash >= 0)
        {
            authority = authority[..slash];
        }

        var query = authority.IndexOf('?');
        if (query >= 0)
        {
            authority = authority[..query];
        }

        var at = authority.LastIndexOf('@');
        if (at >= 0)
        {
            authority = authority[(at + 1)..];
        }

        return (authority.Length == 0 ? url : authority).ToLowerInvariant();
    }

    /// <summary>The <c>.ts</c> ⇄ <c>.m3u8</c> sibling of <paramref name="url"/>, or null when
    /// there is no extension to swap. The extension is tested on the path only; any
    /// query/fragment is carried over untouched.</summary>
    public static string? AlternateFormatUrl(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        var cut = url.Length;
        for (var i = 0; i < url.Length; i++)
        {
            if (url[i] is '?' or '#')
            {
                cut = i;
                break;
            }
        }

        var path = url[..cut];
        var suffix = url[cut..];
        string? from = null;
        if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            from = ".m3u8";
        }
        else if (path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
        {
            from = ".ts";
        }

        if (from is null)
        {
            return null;
        }

        var to = from == ".m3u8" ? ".ts" : ".m3u8";
        return path[..^from.Length] + to + suffix;
    }

    private static readonly Regex FlussonicVod = new(
        @"^(.*/)index-(\d+)-(\d+)\.m3u8((?:\?.*)?)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FlussonicSliding = new(
        @"/timeshift_abs-\d+\.m3u8(?:\?.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TimeshiftPath = new(
        @"^(.+?)/timeshift/([^/]+)/([^/]+)/([^/]+)/([^/]+)/([^/.]+)\.(?:ts|m3u8)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>True for Flussonic's sliding-window archive, which has no MPEG-TS sibling.</summary>
    public static bool IsFlussonicSlidingWindow(string? url) =>
        !string.IsNullOrEmpty(url) && FlussonicSliding.IsMatch(url);

    /// <summary>The MPEG-TS archive of a Flussonic VOD playlist
    /// (<c>…/index-&lt;start&gt;-&lt;duration&gt;.m3u8</c> → <c>…/archive-…ts</c>, query kept),
    /// or null for any other URL.</summary>
    public static string? FlussonicArchiveTs(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        var m = FlussonicVod.Match(url);
        return m.Success ? $"{m.Groups[1].Value}archive-{m.Groups[2].Value}-{m.Groups[3].Value}.ts{m.Groups[4].Value}" : null;
    }

    private static string? PathOnly(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        var q = url.IndexOf('?');
        return q >= 0 ? url[..q] : url;
    }

    /// <summary>The untried other-format URL for this item, or null. Live needs at least one
    /// AUTO_RETRY first (Core gates the live swap on <c>autoRetries &gt;= 1</c>); an archive is
    /// never swapped <i>to</i> <c>.m3u8</c> — an <c>.m3u8</c> archive goes back to <c>.ts</c>
    /// (Flussonic archive form when recognised) at once. A request refusal (403/429/session
    /// limit…) rules the swap out entirely.</summary>
    public static string? AltFormatCandidate(
        bool live, bool isArchive, string? baseUrl, string? currentUrl,
        int autoRetries, bool triedAltFormat, int? httpStatus)
    {
        if (triedAltFormat || string.IsNullOrEmpty(baseUrl) || IsRequestRefusal(httpStatus))
        {
            return null;
        }

        if (live)
        {
            if (autoRetries < 1)
            {
                return null;
            }

            var alt = AlternateFormatUrl(baseUrl);
            return alt is not null && alt != currentUrl ? alt : null;
        }

        if (!isArchive || IsFlussonicSlidingWindow(baseUrl))
        {
            return null;
        }

        var path = PathOnly(baseUrl);
        if (path is null || !path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var archive = FlussonicArchiveTs(baseUrl) ?? AlternateFormatUrl(baseUrl);
        return archive is not null && archive != currentUrl ? archive : null;
    }

    /// <summary>The <c>timeshift.php</c> query form of a path-style Xtream catch-up URL, or
    /// null when <paramref name="url"/> is not one (or the rung is spent / content is live).</summary>
    public static string? CatchupPhpCandidate(bool live, string? currentUrl, bool triedCatchupPhp)
    {
        if (live || triedCatchupPhp)
        {
            return null;
        }

        return TimeshiftPhpAlternate(currentUrl);
    }

    /// <summary>Convert <c>…/timeshift/user/pass/duration/start/streamId.ts</c> into
    /// <c>…/streaming/timeshift.php?username=…&amp;password=…&amp;stream=…&amp;start=…&amp;duration=…</c>.</summary>
    public static string? TimeshiftPhpAlternate(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        var m = TimeshiftPath.Match(url);
        if (!m.Success)
        {
            return null;
        }

        return $"{m.Groups[1].Value}/streaming/timeshift.php" +
            $"?username={QueryValue(m.Groups[2].Value)}&password={QueryValue(m.Groups[3].Value)}" +
            $"&stream={m.Groups[6].Value}&start={m.Groups[5].Value}&duration={m.Groups[4].Value}";
    }

    /// <summary>A path segment re-encoded as a query value: decoded first (keeping <c>+</c>
    /// literal), then encoded again.</summary>
    private static string QueryValue(string pathSegment)
    {
        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(pathSegment.Replace("+", "%2B"));
        }
        catch (UriFormatException)
        {
            decoded = pathSegment;
        }

        return Uri.EscapeDataString(decoded);
    }
}
