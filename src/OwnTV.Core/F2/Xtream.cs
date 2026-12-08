using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OwnTV.Core.F2;

/// <summary>Connection details for an Xtream Codes panel. Credentials stay out of logs and URLs shown to users.</summary>
public sealed record XtreamAccount(
    string ServerUrl,
    string Username,
    string Password,
    bool PreferHls = false,
    string? UserAgent = null);

public sealed record XtreamCategory(string Id, string Name);

public sealed record XtreamLiveStream(
    string StreamId,
    string Name,
    string? Icon,
    string? EpgChannelId,
    string? CategoryId,
    int? Number,
    bool Archive = false,
    int ArchiveDays = 0,
    string? DirectSource = null);

public sealed record XtreamVod(
    string StreamId,
    string Name,
    string? Icon,
    double? Rating,
    string? Plot,
    string? CategoryId,
    string? ContainerExtension,
    long? Added);

public sealed record XtreamSeries(
    string SeriesId,
    string Name,
    string? Cover,
    string? Plot,
    double? Rating,
    string? CategoryId,
    int? Year,
    long? Added,
    long? LastModified);

public sealed record XtreamEpisode(
    string Id,
    int SeasonNumber,
    int EpisodeNumber,
    string Title,
    string? ContainerExtension,
    long? AirDateMs,
    string? ImageUrl);

public sealed record XtreamScheduleEntry(string Title, string? Description, long StartUtcMs, long StopUtcMs);

public sealed record XtreamAccountDetails(
    long? ExpiryUtcMs,
    bool HlsSupported,
    int MaxConnections,
    int ActiveConnections,
    string? Status,
    bool AuthOk,
    bool Trial,
    string? ServerTimeZone);

public enum HlsProbeKind
{
    Served,
    Busy,
    NotServed,
    Inconclusive
}

public sealed record HlsProbeResult(HlsProbeKind Kind, int? HttpCode = null, string? Reason = null);

/// <summary>
/// URL rules from OwnTV_Core 1.0.72. The query forms are URL-encoded; path credentials are encoded
/// only where a raw character would cut a path segment short.
/// </summary>
public static class XtreamUrl
{
    private const string PathSafe = "-._~!$&'()*+,;=:@";
    private const string Hex = "0123456789ABCDEF";

    public static string PathSegment(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var bytes = System.Text.Encoding.UTF8.GetBytes(value);
        var result = new System.Text.StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            var c = (char)b;
            if (b < 0x80 && (char.IsLetterOrDigit(c) || PathSafe.IndexOf(c) >= 0))
            {
                result.Append(c);
            }
            else
            {
                result.Append('%').Append(Hex[b >> 4]).Append(Hex[b & 0x0F]);
            }
        }
        return result.ToString();
    }

    public static string Base(XtreamAccount account) => account.ServerUrl.TrimEnd('/');

    public static string Api(XtreamAccount account, string action, string extra = "")
    {
        var user = Uri.EscapeDataString(account.Username ?? string.Empty);
        var pass = Uri.EscapeDataString(account.Password ?? string.Empty);
        return $"{Base(account)}/player_api.php?username={user}&password={pass}&action={action}{extra}";
    }

    public static string Account(XtreamAccount account) =>
        $"{Base(account)}/player_api.php?username={Uri.EscapeDataString(account.Username ?? string.Empty)}&password={Uri.EscapeDataString(account.Password ?? string.Empty)}";

    public static string Xmltv(XtreamAccount account) =>
        $"{Base(account)}/xmltv.php?username={Uri.EscapeDataString(account.Username ?? string.Empty)}&password={Uri.EscapeDataString(account.Password ?? string.Empty)}";

    public static string Live(XtreamAccount account, string streamId, bool hls = false) =>
        $"{Base(account)}/live/{Credentials(account)}/{PathSegment(streamId)}.{(hls ? "m3u8" : "ts")}";

    public static string Movie(XtreamAccount account, string streamId, string? container = null) =>
        $"{Base(account)}/movie/{Credentials(account)}/{PathSegment(streamId)}.{container ?? "mp4"}";

    public static string Episode(XtreamAccount account, string episodeId, string? container = null) =>
        $"{Base(account)}/series/{Credentials(account)}/{PathSegment(episodeId)}.{container ?? "mp4"}";

    public static string Timeshift(
        XtreamAccount account,
        string streamId,
        DateTimeOffset start,
        int durationMinutes,
        TimeZoneInfo zone,
        bool hls = false)
    {
        var local = TimeZoneInfo.ConvertTime(start, zone);
        var stamp = local.ToString("yyyy-MM-dd:HH-mm", CultureInfo.InvariantCulture);
        var minutes = Math.Max(1, durationMinutes);
        return $"{Base(account)}/timeshift/{Credentials(account)}/{minutes}/{stamp}/{PathSegment(streamId)}.{(hls ? "m3u8" : "ts")}";
    }

    /// <summary>
    /// Some panels only serve the PHP form of a path-style timeshift URL. Credentials decoded from a
    /// path keep literal '+' (a query would otherwise turn it into a space).
    /// </summary>
    public static string? TimeshiftPhpAlternate(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.FindIndex(parts, p => string.Equals(p, "timeshift", StringComparison.OrdinalIgnoreCase));
        if (index < 0 || index + 5 >= parts.Length) return null;
        var prefix = url[..(url.IndexOf("/timeshift/", StringComparison.OrdinalIgnoreCase) >= 0
            ? url.IndexOf("/timeshift/", StringComparison.OrdinalIgnoreCase)
            : 0)];
        if (string.IsNullOrWhiteSpace(prefix)) return null;
        var stream = parts[index + 5];
        var dot = stream.LastIndexOf('.');
        if (dot > 0) stream = stream[..dot];
        return $"{prefix}/streaming/timeshift.php?username={Query(parts[index + 1])}" +
               $"&password={Query(parts[index + 2])}&stream={Query(stream)}" +
               $"&start={Query(parts[index + 4])}&duration={Query(parts[index + 3])}";
    }

    private static string Query(string pathSegment)
    {
        var decoded = Uri.UnescapeDataString(pathSegment.Replace("+", "%2B"));
        return Uri.EscapeDataString(decoded);
    }

    private static string Credentials(XtreamAccount account) =>
        $"{PathSegment(account.Username)}/{PathSegment(account.Password)}";
}

/// <summary>
/// Provider links handed out as "M3U" are often really Xtream accounts. Importing them as Xtream
/// fixes VOD/series classification and avoids panels that reject <c>get.php</c>.
/// </summary>
public sealed record XtreamM3uLink(string Server, string Username, string Password, bool PreferHls)
{
    public static XtreamM3uLink? Parse(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var clean = url.Trim().Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase);
        if (!Uri.TryCreate(clean, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        if (!uri.AbsolutePath.EndsWith("/get.php", StringComparison.OrdinalIgnoreCase)) return null;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq < 0 ? pair : pair[..eq];
            var value = eq < 0 ? string.Empty : pair[(eq + 1)..];
            values[key] = Uri.UnescapeDataString(value);
        }
        if (!values.TryGetValue("username", out var user) || string.IsNullOrWhiteSpace(user)) return null;
        if (!values.TryGetValue("password", out var pass) || string.IsNullOrWhiteSpace(pass)) return null;
        var path = uri.GetLeftPart(UriPartial.Path);
        var server = path[..path.LastIndexOf('/')];
        var output = values.GetValueOrDefault("output")?.ToLowerInvariant();
        var preferHls = output is "m3u8" or "hls" || values.ContainsKey("hls");
        return new XtreamM3uLink(server, user, pass, preferHls);
    }
}

/// <summary>Tolerant reading of the untyped values panels send for one field.</summary>
internal static class XtreamJson
{
    public static string? String(JsonElement o, string name)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "1",
            JsonValueKind.False => "0",
            _ => null
        };
    }

    public static int Int(JsonElement o, string name, int fallback = 0)
    {
        var s = String(o, name);
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : fallback;
    }

    public static long Long(JsonElement o, string name, long fallback = 0)
    {
        var s = String(o, name);
        return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : fallback;
    }

    public static double? Double(JsonElement o, string name)
    {
        var s = String(o, name);
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    public static bool Bool(JsonElement o, string name)
    {
        var s = String(o, name);
        if (string.IsNullOrWhiteSpace(s)) return false;
        if (bool.TryParse(s, out var b)) return b;
        return s.Trim() == "1";
    }

    public static bool? OptionalBool(JsonElement o, string name)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out _)) return null;
        return Bool(o, name);
    }
}

/// <summary>
/// Reads large top-level JSON arrays one item at a time, so a 340k-channel response never sits in
/// memory as one object graph.
/// </summary>
public static class XtreamCatalogParser
{
    private static readonly JsonSerializerOptions Options = new()
    {
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNameCaseInsensitive = false,
    };

    public static async IAsyncEnumerable<JsonElement> ArrayAsync(
        Stream stream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var item in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, Options, ct).ConfigureAwait(false))
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                yield return item;
            }
        }
    }

    public static XtreamCategory Category(JsonElement o)
    {
        var id = XtreamJson.String(o, "category_id") ?? string.Empty;
        return new XtreamCategory(id, XtreamJson.String(o, "category_name") ?? id);
    }

    public static XtreamLiveStream Live(JsonElement o)
    {
        var id = XtreamJson.String(o, "stream_id") ?? string.Empty;
        return new XtreamLiveStream(
            id,
            XtreamJson.String(o, "name") ?? id,
            Blank(XtreamJson.String(o, "stream_icon")),
            Blank(XtreamJson.String(o, "epg_channel_id")),
            Blank(XtreamJson.String(o, "category_id")),
            XtreamJson.Int(o, "num") is var n && n > 0 ? n : null,
            XtreamJson.Bool(o, "tv_archive"),
            XtreamJson.Int(o, "tv_archive_duration"),
            Blank(XtreamJson.String(o, "direct_source")));
    }

    public static XtreamVod Vod(JsonElement o)
    {
        var id = XtreamJson.String(o, "stream_id") ?? string.Empty;
        return new XtreamVod(
            id,
            XtreamJson.String(o, "name") ?? id,
            Blank(XtreamJson.String(o, "stream_icon")),
            XtreamJson.Double(o, "rating"),
            Blank(XtreamJson.String(o, "plot")),
            Blank(XtreamJson.String(o, "category_id")),
            Blank(XtreamJson.String(o, "container_extension")),
            NullIfZero(XtreamJson.Long(o, "added")));
    }

    public static XtreamSeries Series(JsonElement o)
    {
        var id = XtreamJson.String(o, "series_id") ?? string.Empty;
        return new XtreamSeries(
            id,
            XtreamJson.String(o, "name") ?? id,
            Blank(XtreamJson.String(o, "cover")),
            Blank(XtreamJson.String(o, "plot")),
            XtreamJson.Double(o, "rating"),
            Blank(XtreamJson.String(o, "category_id")),
            XtreamJson.Int(o, "year") is var y && y > 0 ? y : null,
            NullIfZero(XtreamJson.Long(o, "added")),
            NullIfZero(XtreamJson.Long(o, "last_modified")));
    }

    public static IReadOnlyList<XtreamEpisode> Episodes(JsonElement root)
    {
        var list = new List<XtreamEpisode>();
        if (!root.TryGetProperty("episodes", out var episodes)) return list;

        if (episodes.ValueKind == JsonValueKind.Object)
        {
            foreach (var seasonProperty in episodes.EnumerateObject())
            {
                var season = int.TryParse(seasonProperty.Name, out var s) ? s : 0;
                if (seasonProperty.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in seasonProperty.Value.EnumerateArray())
                    {
                        AddEpisode(item, season, list);
                    }
                }
                else if (seasonProperty.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var keyedEpisode in seasonProperty.Value.EnumerateObject())
                    {
                        if (int.TryParse(keyedEpisode.Name, out _) && keyedEpisode.Value.ValueKind == JsonValueKind.Object)
                        {
                            AddEpisode(keyedEpisode.Value, season, list);
                        }
                    }
                }
            }
        }
        else if (episodes.ValueKind == JsonValueKind.Array)
        {
            var seasonIndex = 0;
            foreach (var item in episodes.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Array)
                {
                    foreach (var inner in item.EnumerateArray())
                    {
                        AddEpisode(inner, seasonIndex, list);
                    }
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    var numericProperty = item.EnumerateObject().FirstOrDefault(property => int.TryParse(property.Name, out _));
                    if (numericProperty.Value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var keyed in item.EnumerateObject())
                        {
                            if (int.TryParse(keyed.Name, out _) && keyed.Value.ValueKind == JsonValueKind.Object)
                            {
                                AddEpisode(keyed.Value, seasonIndex, list);
                            }
                        }
                    }
                    else
                    {
                        AddEpisode(item, 0, list);
                    }
                }

                seasonIndex++;
            }
        }

        var positions = new Dictionary<int, int>();
        var numbered = new List<XtreamEpisode>(list.Count);
        foreach (var episode in list)
        {
            var position = positions.GetValueOrDefault(episode.SeasonNumber) + 1;
            positions[episode.SeasonNumber] = position;
            numbered.Add(episode.EpisodeNumber > 0 ? episode : episode with { EpisodeNumber = position });
        }

        return numbered;
    }

    private static void AddEpisode(JsonElement item, int seasonFallback, List<XtreamEpisode> list)
    {
        if (item.ValueKind != JsonValueKind.Object) return;
        if (XtreamJson.String(item, "id") is not { } id) return;

        var season = XtreamJson.Int(item, "season", seasonFallback);
        if (season <= 0) season = seasonFallback;
        var title = XtreamJson.String(item, "title") ?? string.Empty;
        var extension = Blank(XtreamJson.String(item, "container_extension"));
        var image = EpisodeImage(item);
        var airDate = EpisodeDateMs(item);
        var added = XtreamJson.Long(item, "added");
        if (added > 0) added *= 1000;

        if (item.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
        {
            image ??= EpisodeImage(info);
            airDate ??= EpisodeDateMs(info);
            if (airDate is null && XtreamJson.Long(info, "added") > 0)
            {
                airDate = XtreamJson.Long(info, "added") * 1000;
            }
        }

        airDate ??= added > 0 ? added : null;
        list.Add(new XtreamEpisode(
            id,
            season,
            XtreamJson.Int(item, "episode_num"),
            title.Trim(),
            extension,
            airDate,
            image));
    }

    private static string? EpisodeImage(JsonElement item)
    {
        foreach (var key in new[] { "movie_image", "cover_big", "stream_icon" })
        {
            var value = XtreamJson.String(item, key);
            if (value is null) continue;

            var trimmed = value.Trim();
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
        }

        return null;
    }

    private static long? EpisodeDateMs(JsonElement item)
    {
        string? raw = null;
        foreach (var key in new[] { "release_date", "releaseDate", "releasedate", "air_date", "airdate" })
        {
            if (XtreamJson.String(item, key) is { } value && !string.IsNullOrWhiteSpace(value))
            {
                raw = value;
                break;
            }
        }

        if (raw is null) return null;
        raw = raw.Trim();
        if (raw is "0000-00-00" or "0000-00-00 00:00:00") return null;
        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            return seconds > 0 ? seconds * 1000 : null;
        }

        return DateMs(raw);
    }

    public static XtreamAccountDetails Account(JsonElement root)
    {
        var user = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("user_info", out var u) && u.ValueKind == JsonValueKind.Object ? u : default;
        var server = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("server_info", out var s) && s.ValueKind == JsonValueKind.Object ? s : default;
        var formats = new List<string>();
        foreach (var field in new[] { "allowed_output_formats", "user_output_formats" })
        {
            if (user.ValueKind == JsonValueKind.Object && user.TryGetProperty(field, out var f))
            {
                if (f.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in f.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { } value) formats.Add(value);
                    }
                }
                else if (f.ValueKind == JsonValueKind.String && f.GetString() is { } text)
                {
                    formats.Add(text);
                }
            }
        }
        var authOk = user.ValueKind != JsonValueKind.Object ||
                     !user.TryGetProperty("auth", out _) ||
                     XtreamJson.Bool(user, "auth");
        return new XtreamAccountDetails(
            NullIfZero(XtreamJson.Long(user, "exp_date") * 1000),
            formats.Any(f => f.Contains("m3u8", StringComparison.OrdinalIgnoreCase)),
            Math.Max(0, XtreamJson.Int(user, "max_connections")),
            XtreamJson.Int(user, "active_cons", -1),
            Blank(XtreamJson.String(user, "status")),
            authOk,
            XtreamJson.String(user, "is_trial")?.Trim() == "1" || XtreamJson.Bool(user, "is_trial"),
            XtreamServerTimeZone.Resolve(
                Blank(XtreamJson.String(server, "timezone")),
                Blank(XtreamJson.String(server, "time_now")),
                NullIfZero(XtreamJson.Long(server, "timestamp_now"))));
    }

    public static IReadOnlyList<XtreamScheduleEntry> Schedule(JsonElement root, bool archivedOnly)
    {
        var result = new List<XtreamScheduleEntry>();
        if (!root.TryGetProperty("epg_listings", out var listings) || listings.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in listings.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var archived = XtreamJson.OptionalBool(item, "has_archive");
            if (archivedOnly && archived == false) continue;
            var title = DecodeBase64(XtreamJson.String(item, "title") ?? string.Empty).Trim();
            if (archivedOnly && title.Length == 0) continue;
            var start = XtreamJson.Long(item, "start_timestamp");
            var stop = XtreamJson.Long(item, "stop_timestamp");
            if (start <= 0 || stop <= start) continue;
            result.Add(new XtreamScheduleEntry(
                title.Length == 0 ? "—" : title,
                DecodeBase64(XtreamJson.String(item, "description") ?? string.Empty).Trim(),
                start * 1000,
                stop * 1000));
        }
        return result.OrderBy(x => x.StartUtcMs).ToList();
    }

    private static string DecodeBase64(string value)
    {
        try
        {
            var bytes = Convert.FromBase64String(value);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch (FormatException)
        {
            return value;
        }
    }

    private static long? DateMs(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)) return seconds * 1000;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.ToUnixTimeMilliseconds() : null;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static long? NullIfZero(long value) => value == 0 ? null : value;
}

/// <summary>
/// The zone an Xtream panel writes timeshift starts in. A real zone ID wins; otherwise the offset
/// between the panel's local clock and its unix clock, rounded to a quarter hour.
/// </summary>
public static class XtreamServerTimeZone
{
    public static string? Resolve(string? name, string? localClock, long? unixSeconds)
    {
        var candidate = name?.Trim();
        if (!string.IsNullOrEmpty(candidate) && TryFind(candidate, out _)) return candidate;
        if (string.IsNullOrWhiteSpace(localClock) || unixSeconds is null or <= 0) return null;
        if (!DateTimeOffset.TryParseExact(
                localClock.Trim(),
                "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var local))
        {
            return null;
        }
        var assumedUtc = new DateTimeOffset(local.DateTime, TimeSpan.Zero);
        var quarters = (int)Math.Round((assumedUtc.ToUnixTimeMilliseconds() - unixSeconds.Value * 1000L) / 900_000.0,
            MidpointRounding.AwayFromZero);
        if (quarters < -48 || quarters > 56) return null;
        var minutes = Math.Abs(quarters) * 15;
        var sign = quarters < 0 ? '-' : '+';
        return $"GMT{sign}{minutes / 60:00}:{minutes % 60:00}";
    }

    public static TimeZoneInfo ToTimeZone(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id) && TryFind(id, out var zone)) return zone;
        return TimeZoneInfo.Utc;
    }

    private static bool TryFind(string id, out TimeZoneInfo zone)
    {
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windows) &&
                TimeZoneInfo.TryFindSystemTimeZoneById(windows, out var converted) &&
                converted is not null)
            {
                zone = converted;
                return true;
            }
        }
        catch (InvalidTimeZoneException)
        {
        }
        zone = TimeZoneInfo.Utc;
        return false;
    }
}
