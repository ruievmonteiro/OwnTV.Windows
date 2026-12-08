using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using OwnTV.Core.Domain;

namespace OwnTV.Core.F2;

/// <summary>
/// A standalone XMLTV feed. Stored with a negative synthetic id so it can never collide with a
/// catalog source; the list order is the guide priority, exactly as in Core 1.0.72.
/// </summary>
public sealed record EpgFeed(
    long Id,
    string Name,
    string Url,
    string? UserAgent = null,
    long? LastSyncAtMs = null,
    string? LastError = null,
    long? SourceId = null);

public static class EpgFeedJson
{
    public static IReadOnlyList<EpgFeed> Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var result = new List<EpgFeed>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = Number(item, "id");
                var name = Text(item, "name");
                var url = Text(item, "url");
                if (id is null || name is null || url is null) continue;
                result.Add(new EpgFeed(
                    id.Value,
                    name,
                    url,
                    Blank(Text(item, "ua")),
                    Number(item, "at"),
                    Blank(Text(item, "err"))));
            }
            return result;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string Write(IReadOnlyList<EpgFeed> feeds)
    {
        var options = new JsonWriterOptions { Indented = false };
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, options))
        {
            writer.WriteStartArray();
            foreach (var feed in feeds)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", feed.Id);
                writer.WriteString("name", feed.Name);
                writer.WriteString("url", feed.Url);
                if (!string.IsNullOrWhiteSpace(feed.UserAgent)) writer.WriteString("ua", feed.UserAgent);
                if (feed.LastSyncAtMs.HasValue) writer.WriteNumber("at", feed.LastSyncAtMs.Value);
                if (!string.IsNullOrWhiteSpace(feed.LastError)) writer.WriteString("err", feed.LastError);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string? Text(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Number(JsonElement o, string name)
    {
        if (!o.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s)) return s;
        return null;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

public sealed record EpgFeedMerge(
    IReadOnlyList<EpgFeed> Feeds,
    long NextId,
    IReadOnlyDictionary<long, long> IdMap);

/// <summary>Restore merge: shared URLs keep their device id and local sync state but take the backup's name/UA/order.</summary>
public static class EpgFeedMerger
{
    public static EpgFeedMerge Merge(IReadOnlyList<EpgFeed> existing, IReadOnlyList<EpgFeed> incoming, long nextId)
    {
        var merged = existing.ToList();
        var existingIds = existing.Select(f => f.Id).ToHashSet();
        var map = new Dictionary<long, long>();
        var next = nextId;
        foreach (var source in incoming)
        {
            var match = merged.FirstOrDefault(f => string.Equals(f.Url.Trim(), source.Url.Trim(), StringComparison.Ordinal));
            if (match is not null)
            {
                var index = merged.IndexOf(match);
                merged[index] = match with { Name = source.Name, UserAgent = source.UserAgent ?? match.UserAgent };
                map[source.Id] = match.Id;
            }
            else
            {
                var added = source with { Id = next, LastSyncAtMs = null, LastError = null };
                next--;
                merged.Add(added);
                map[source.Id] = added.Id;
            }
        }
        var shared = incoming.Select(f => map.GetValueOrDefault(f.Id)).Where(existingIds.Contains).Distinct().ToList();
        var wanted = shared.ToHashSet();
        var byId = merged.ToDictionary(f => f.Id);
        var order = shared.GetEnumerator();
        var ordered = merged.Select(f => wanted.Contains(f.Id) && order.MoveNext() ? byId[order.Current] : f).ToList();
        return new EpgFeedMerge(ordered, next, map);
    }

    public static IReadOnlyList<EpgFeed>? Move(IReadOnlyList<EpgFeed> feeds, long id, bool up)
    {
        var from = feeds.ToList().FindIndex(f => f.Id == id);
        if (from < 0) return null;
        var to = up ? from - 1 : from + 1;
        if (to < 0 || to >= feeds.Count) return null;
        var list = feeds.ToList();
        var item = list[from];
        list.RemoveAt(from);
        list.Insert(to, item);
        return list;
    }
}

/// <summary>Drops the second copy of a programme inside one feed, while the feed is being read.</summary>
public sealed class FeedDedupe
{
    private sealed record Slot(long Start, long Stop, string Title);
    private readonly Dictionary<string, List<Slot>> _byChannel = new(StringComparer.OrdinalIgnoreCase);

    public bool Accept(string channelKey, long startMs, long stopMs, string title)
    {
        if (!_byChannel.TryGetValue(channelKey, out var slots))
        {
            slots = [];
            _byChannel[channelKey] = slots;
        }
        if (slots.Any(s => s.Title == title && s.Start < stopMs && startMs < s.Stop)) return false;
        slots.Add(new Slot(startMs, stopMs, title));
        return true;
    }
}

/// <summary>
/// Settles overlapping guide rows by the EPG sources list: the highest-ranked feed with programmes
/// for a channel is drawn in full, lower feeds only fill the time it leaves empty.
/// </summary>
public static class EpgPriority
{
    public static IReadOnlyList<Programme> Resolve(IReadOnlyList<Programme> rows, IReadOnlyList<long> sourceIds)
    {
        if (rows.Count < 2) return Dedupe(rows);
        var rank = sourceIds.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        int RankOf(Programme p) => rank.GetValueOrDefault(p.SourceId, int.MaxValue);
        if (rows.All(p => RankOf(p) == RankOf(rows[0]))) return Dedupe(rows);
        var kept = new List<Programme>(rows.Count);
        foreach (var group in rows.GroupBy(RankOf).OrderBy(g => g.Key))
        {
            var higher = kept.ToList();
            foreach (var row in group)
            {
                if (!higher.Any(h => h.StartUtc < row.EndUtc && row.StartUtc < h.EndUtc)) kept.Add(row);
            }
        }
        return Dedupe(kept);
    }

    private static IReadOnlyList<Programme> Dedupe(IReadOnlyList<Programme> rows)
    {
        var kept = new List<Programme>(rows.Count);
        foreach (var row in rows.OrderBy(r => r.StartUtc))
        {
            if (kept.Any(k => k.Title == row.Title && k.StartUtc < row.EndUtc && row.StartUtc < k.EndUtc)) continue;
            kept.Add(row);
        }
        return kept;
    }
}

/// <summary>Archive-fill rules from Core 1.0.72: gaps only, no feed rows replaced or overlapped.</summary>
public static class ArchiveGuidePlan
{
    public const long RefetchMs = 6 * 60 * 60 * 1000L;
    public const long RetryMs = 30 * 60 * 1000L;
    public const int DefaultCatchupDays = 7;
    private const long StoreBase = 1_000_000_000L;

    public static long StoreId(long playlistSourceId) => -(StoreBase + playlistSourceId);

    public static bool Due(long? lastTryMs, long nowMs) =>
        !lastTryMs.HasValue || nowMs - lastTryMs.Value >= RefetchMs;

    public static long FailedAt(long nowMs) => nowMs - RefetchMs + RetryMs;

    public static long WindowStart(long nowMs, int catchupDays, long maxBackMs)
    {
        var days = (catchupDays > 0 ? catchupDays : DefaultCatchupDays) < 1 ? 1 : (catchupDays > 0 ? catchupDays : DefaultCatchupDays);
        var back = Math.Min(days * 24L * 60 * 60 * 1000, maxBackMs);
        return nowMs - back;
    }

    public static IReadOnlyList<XtreamScheduleEntry> ToStore(
        IReadOnlyList<XtreamScheduleEntry> listings,
        IReadOnlyList<(long Start, long Stop)> feedRows,
        long windowStartMs,
        long nowMs)
    {
        if (feedRows.Count == 0) return [];
        return listings
            .Where(e => e.StartUtcMs >= windowStartMs && e.StartUtcMs < e.StopUtcMs && e.StopUtcMs <= nowMs)
            .Where(e => e.Title.Trim().Length > 0)
            .Where(e => !feedRows.Any(r => e.StartUtcMs < r.Stop && r.Start < e.StopUtcMs))
            .GroupBy(e => e.StartUtcMs)
            .Select(g => g.First())
            .OrderBy(e => e.StartUtcMs)
            .ToList();
    }

    public static bool Changed(IReadOnlyList<XtreamScheduleEntry> keep, IReadOnlyList<long> storedStarts) =>
        !keep.Select(e => e.StartUtcMs).SequenceEqual(storedStarts.Order());
}

/// <summary>
/// Builds catch-up URLs for M3U templates and Xtream timeshift paths. All substitutions are pure.
/// </summary>
public static class CatchupUrl
{
    private static readonly string[] StartTokens = ["start", "utc", "start-timestamp", "utcstart"];
    private static readonly string[] EndTokens = ["end", "utcend", "end-timestamp", "stop"];
    private static readonly string[] NowTokens = ["lutc", "now", "timenow", "currenttime", "timestamp"];
    private const string DateLetters = "YmdHMS";
    private static readonly Regex Token = new(@"\$?\{([A-Za-z_][A-Za-z0-9_-]*)(?::([^}]*))?\}", RegexOptions.Compiled);
    private static readonly Regex Legacy = new(@"\$\{\((b|e)\)([^}]+?)(?::(utc))?\}", RegexOptions.Compiled);

    public static string FromTemplate(
        string template,
        DateTimeOffset start,
        DateTimeOffset end,
        DateTimeOffset now,
        TimeZoneInfo? zone = null)
    {
        var tz = zone ?? TimeZoneInfo.Utc;
        var filled = Legacy.Replace(template, match =>
        {
            var instant = match.Groups[1].Value == "b" ? start : end;
            var format = match.Groups[2].Value;
            var useUtc = match.Groups[3].Success;
            if (format.Equals("timestamp", StringComparison.OrdinalIgnoreCase)) return instant.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            try
            {
                var local = useUtc ? instant.ToUniversalTime() : TimeZoneInfo.ConvertTime(instant, tz);
                if (format.Contains('y') || Regex.IsMatch(format, "([yMLwdDFuHkKhmsS])\\1+")) return local.ToString(format, CultureInfo.InvariantCulture);
                return format.All(c => !char.IsLetter(c) || DateLetters.Contains(c)) && format.Any(char.IsLetter)
                    ? FormatLetters(local, format)
                    : match.Value;
            }
            catch (FormatException)
            {
                return match.Value;
            }
        });

        var startS = start.ToUnixTimeSeconds();
        var endS = end.ToUnixTimeSeconds();
        var durationS = Math.Max(0, (end - start).TotalSeconds).ToString("0", CultureInfo.InvariantCulture);
        var offsetS = Math.Max(0, (now - start).TotalSeconds).ToString("0", CultureInfo.InvariantCulture);
        return Token.Replace(filled, match =>
        {
            var raw = match.Groups[1].Value;
            var name = raw.ToLowerInvariant();
            var arg = match.Groups[2].Success ? match.Groups[2].Value : null;
            DateTimeOffset? instant = StartTokens.Contains(name) ? start : EndTokens.Contains(name) ? end : NowTokens.Contains(name) ? now : null;
            if (arg is not null)
            {
                if (instant.HasValue && arg.Length > 0) return FormatLetters(TimeZoneInfo.ConvertTime(instant.Value, tz), arg);
                if (name == "duration") return Divide(durationS, arg) ?? match.Value;
                if (name == "offset") return Divide(offsetS, arg) ?? match.Value;
                return match.Value;
            }
            if (instant.HasValue) return instant.Value.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            if (name == "duration") return durationS;
            if (name == "offset") return offsetS;
            if (raw.Length == 1 && DateLetters.Contains(raw[0])) return FormatLetters(TimeZoneInfo.ConvertTime(start, tz), raw);
            return match.Value;
        });
    }

    public static string? ForXtream(XtreamAccount account, string streamId, DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone, bool preferHls)
    {
        if (string.IsNullOrWhiteSpace(streamId)) return null;
        var minutes = Math.Max(1, (int)Math.Ceiling((end - start).TotalMinutes));
        return XtreamUrl.Timeshift(account, streamId, start, minutes, zone, preferHls);
    }

    public static string? TimeshiftPhpAlternate(string? url) => XtreamUrl.TimeshiftPhpAlternate(url);

    public static string JoinQuery(string baseUrl, string fragment)
    {
        if (fragment.Length == 0) return baseUrl;
        var body = fragment.TrimStart('?', '&');
        return baseUrl.Contains('?') ? $"{baseUrl}&{body}" : $"{baseUrl}?{body}";
    }

    public static string? ForM3u(
        string liveUrl,
        string? type,
        string? template,
        DateTimeOffset start,
        DateTimeOffset end,
        DateTimeOffset now,
        TimeZoneInfo zone,
        int correctionMin,
        bool seekable)
    {
        var correctedStart = start.AddMinutes(correctionMin);
        var correctedEnd = end.AddMinutes(correctionMin);
        var kind = type?.Trim().ToLowerInvariant();
        var source = template?.Trim();
        if (!string.IsNullOrEmpty(source) && kind == "append") return JoinQuery(liveUrl, FromTemplate(source, correctedStart, correctedEnd, now, zone));
        if (!string.IsNullOrEmpty(source)) return FromTemplate(source, correctedStart, correctedEnd, now, zone);
        if (kind is "shift" or "timeshift" or "default") return JoinQuery(liveUrl, FromTemplate("?utc={utc}&lutc={lutc}", correctedStart, correctedEnd, now, zone));
        if (kind?.StartsWith("flussonic", StringComparison.Ordinal) == true) return Flussonic(liveUrl, correctedStart, correctedEnd, seekable);
        if (kind is "xc" or "xtream") return XtreamStyle(liveUrl, correctedStart, correctedEnd, zone);
        return null;
    }

    public static string? FlussonicArchiveTs(string url)
    {
        var match = Regex.Match(url, @"^(.*/)index-(\d+)-(\d+)\.m3u8((?:\?.*)?)$", RegexOptions.IgnoreCase);
        return match.Success ? $"{match.Groups[1].Value}archive-{match.Groups[2].Value}-{match.Groups[3].Value}.ts{match.Groups[4].Value}" : null;
    }

    private static string? Flussonic(string liveUrl, DateTimeOffset start, DateTimeOffset end, bool seekable)
    {
        var queryIndex = liveUrl.IndexOf('?');
        var query = queryIndex < 0 ? string.Empty : liveUrl[queryIndex..];
        var path = queryIndex < 0 ? liveUrl : liveUrl[..queryIndex];
        var slash = path.LastIndexOf('/');
        if (slash <= 0) return null;
        var last = path[(slash + 1)..].ToLowerInvariant();
        var prefix = path[..(slash + 1)];
        var startS = start.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var durationS = Math.Max(1, (long)(end - start).TotalSeconds).ToString(CultureInfo.InvariantCulture);
        var hls = last.EndsWith(".m3u8", StringComparison.Ordinal);
        var ts = last is "mpegts" || last.EndsWith(".ts", StringComparison.Ordinal);
        if (seekable && (hls || ts)) return $"{prefix}index-{startS}-{durationS}.m3u8{query}";
        if (hls) return $"{prefix}timeshift_abs-{startS}.m3u8{query}";
        if (ts) return $"{prefix}archive-{startS}-{durationS}.ts{query}";
        return null;
    }

    private static string? XtreamStyle(string liveUrl, DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone)
    {
        var match = Regex.Match(liveUrl.Split('?')[0], @"^(https?://[^/]+)/(?:live/)?([^/]+)/([^/]+)/(\d+)(?:\.[A-Za-z0-9]+)?$", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        var local = TimeZoneInfo.ConvertTime(start, zone).ToString("yyyy-MM-dd:HH-mm", CultureInfo.InvariantCulture);
        var minutes = Math.Max(1, (int)Math.Ceiling((end - start).TotalMinutes));
        return $"{match.Groups[1].Value}/streaming/timeshift.php?username={Uri.EscapeDataString(match.Groups[2].Value)}" +
               $"&password={Uri.EscapeDataString(match.Groups[3].Value)}&stream={match.Groups[4].Value}" +
               $"&start={local}&duration={minutes}";
    }

    private static string? Divide(string value, string arg) =>
        int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 && int.TryParse(value, out var s)
            ? (s / n).ToString(CultureInfo.InvariantCulture)
            : null;

    private static string FormatLetters(DateTimeOffset instant, string format)
    {
        var result = new System.Text.StringBuilder(format.Length);
        foreach (var c in format)
        {
            result.Append(c switch
            {
                'Y' => instant.Year.ToString(CultureInfo.InvariantCulture),
                'm' => instant.Month.ToString("00", CultureInfo.InvariantCulture),
                'd' => instant.Day.ToString("00", CultureInfo.InvariantCulture),
                'H' => instant.Hour.ToString("00", CultureInfo.InvariantCulture),
                'M' => instant.Minute.ToString("00", CultureInfo.InvariantCulture),
                'S' => instant.Second.ToString("00", CultureInfo.InvariantCulture),
                _ => c.ToString()
            });
        }
        return result.ToString();
    }
}

/// <summary>The "Go back to…" offsets for a catch-up channel, nearest first and strictly inside the window.</summary>
public static class CatchupJumps
{
    private static readonly int[] Offsets =
    [
        15 * 60, 30 * 60, 60 * 60, 2 * 3600, 3 * 3600, 6 * 3600, 12 * 3600,
        24 * 3600, 2 * 24 * 3600, 3 * 24 * 3600, 7 * 24 * 3600
    ];

    public static IReadOnlyList<int> OptionsFor(int windowSeconds) => Offsets.Where(o => o < windowSeconds).ToList();
    public static DateTimeOffset InstantFor(int offsetSeconds, DateTimeOffset now) => now.AddSeconds(-offsetSeconds);
    public static int SelectableDays(int windowSeconds) => windowSeconds / (24 * 3600) + 1;
    public const int MinOffsetSeconds = 60;
}

/// <summary>What happens when a finished catch-up programme ends with auto-play on.</summary>
public static class CatchupContinue
{
    public enum Next { Stop, Live, Programme }

    public static Next Decide(long? nextStartMs, long? nextStopMs, long nowMs)
    {
        if (!nextStartMs.HasValue || !nextStopMs.HasValue) return Next.Stop;
        if (nextStopMs.Value <= nowMs) return Next.Programme;
        if (nextStartMs.Value <= nowMs) return Next.Live;
        return Next.Stop;
    }

    public static bool LiveAfterStall(long? programmeStopMs, long? watchingWallMs, long nowMs) =>
        programmeStopMs.HasValue
            ? programmeStopMs.Value > nowMs
            : watchingWallMs.HasValue && nowMs - watchingWallMs.Value <= 3 * 60_000L;
}
