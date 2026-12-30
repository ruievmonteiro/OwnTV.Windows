namespace OwnTV.Core.Playback;

/// <summary>
/// Per-item HTTP request headers, ported from OwnTV_Core's <c>StreamHeaders</c> /
/// <c>SourceOverrides.headersWithReferer</c>. Stored as one <c>Key: Value</c> per line; the
/// transport layer owns Host/Content-Length/Connection/Transfer-Encoding/Range, which are dropped.
/// </summary>
public static class StreamHeaders
{
    private static readonly Dictionary<string, string> Canonical = new(StringComparer.OrdinalIgnoreCase)
    {
        ["user-agent"] = "User-Agent",
        ["referer"] = "Referer",
        ["referrer"] = "Referer",
        ["origin"] = "Origin",
        ["cookie"] = "Cookie",
        ["authorization"] = "Authorization",
        ["x-forwarded-for"] = "X-Forwarded-For",
    };

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "content-length", "connection", "transfer-encoding", "range",
    };

    /// <summary>Canonical name, or null when empty or reserved.</summary>
    public static string? CanonicalName(string? raw)
    {
        var name = raw?.Trim();
        if (string.IsNullOrEmpty(name) || name.Contains(':') || name.Contains('\n') || name.Contains('\r'))
        {
            return null;
        }

        if (Reserved.Contains(name))
        {
            return null;
        }

        return Canonical.TryGetValue(name, out var canonical) ? canonical : name;
    }

    /// <summary><c>Key: Value</c> per line to a map; blank/malformed lines are skipped.</summary>
    public static Dictionary<string, string> Decode(string? serialized)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(serialized))
        {
            return result;
        }

        foreach (var line in serialized.Split('\n'))
        {
            var sep = line.IndexOf(':');
            if (sep <= 0)
            {
                continue;
            }

            var name = CanonicalName(line[..sep]);
            if (name is null)
            {
                continue;
            }

            var value = line[(sep + 1)..].Trim();
            if (value.Length > 0)
            {
                result[name] = value;
            }
        }

        return result;
    }

    /// <summary>Map to the stored line format, or null when nothing survives.</summary>
    public static string? Encode(IReadOnlyDictionary<string, string> headers)
    {
        var lines = new List<string>();
        foreach (var (key, value) in headers)
        {
            var name = CanonicalName(key);
            var clean = value.Trim().Replace('\n', ' ').Replace('\r', ' ');
            if (name is not null && clean.Length > 0)
            {
                lines.Add($"{name}: {clean}");
            }
        }

        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>
    /// mpv's <c>http-header-fields</c> value: comma-separated <c>Key: Value</c>, User-Agent excluded
    /// (mpv carries it in its own property) and comma-carrying values dropped except Authorization,
    /// whose commas are escaped for mpv's list parser.
    /// </summary>
    public static string ToMpvHeaderFields(IReadOnlyDictionary<string, string> headers)
    {
        var fields = new List<string>();
        foreach (var (key, value) in headers)
        {
            if (string.Equals(key, "User-Agent", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isAuthorization = string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase);
            if (value.Contains(',') && !isAuthorization)
            {
                continue;
            }

            fields.Add($"{key}: {value.Replace(",", "\\,")}");
        }

        return string.Join(",", fields);
    }

    /// <summary>The item's own User-Agent, which overrides the source one when present.</summary>
    public static string? UserAgentOf(IReadOnlyDictionary<string, string> headers) =>
        headers.TryGetValue("User-Agent", out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    /// <summary>The item's own Referer, or null when it declares none.</summary>
    public static string? RefererOf(IReadOnlyDictionary<string, string> headers) =>
        headers.TryGetValue("Referer", out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    /// <summary>
    /// Item headers with the source Referer added when the item declares none (the item's own
    /// Referer is the more specific statement and wins).
    /// </summary>
    public static string? HeadersWithReferer(string? itemHeaders, string? sourceReferer)
    {
        var referer = sourceReferer?.Trim();
        if (string.IsNullOrEmpty(referer))
        {
            return itemHeaders;
        }

        var headers = Decode(itemHeaders);
        if (headers.ContainsKey("Referer"))
        {
            return itemHeaders;
        }

        headers["Referer"] = referer;
        return Encode(headers);
    }
}
