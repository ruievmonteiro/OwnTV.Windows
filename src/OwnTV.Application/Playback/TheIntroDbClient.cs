using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using OwnTV.Application.Ports;

namespace OwnTV.Application.Playback;

/// <summary>A read-only, client-side TheIntroDB v4 lookup with an in-memory cache.</summary>
public sealed class TheIntroDbClient
{
    public const string BaseUrl = "https://api.theintrodb.org/v4";
    public const long MinSegmentLengthMs = 3_000;
    public const long MissTtlMs = 30 * 60_000L;
    public const int MaxEntries = 300;

    private readonly HttpClient _http;
    private readonly object _gate = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private long _blockedUntilTicks;
    private long _hitTicks;

    public TheIntroDbClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("OwnTV");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>
    /// Returns normalised segments, or an empty list when the service has none, is unavailable or
    /// has asked us to back off. Failures are silent by design; an optional user key is sent only
    /// as a Bearer header for this one request and is never logged or persisted by this client.
    /// </summary>
    public async Task<IReadOnlyList<SkipSegment>> SegmentsAsync(
        int tmdbId,
        int? season,
        int? episode,
        long durationMs,
        string? apiKey,
        CancellationToken ct = default)
    {
        var key = string.Join(':', tmdbId, season?.ToString(CultureInfo.InvariantCulture) ?? "-",
            episode?.ToString(CultureInfo.InvariantCulture) ?? "-");
        var now = Environment.TickCount64;
        if (durationMs <= 0)
        {
            return [];
        }

        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var hit) &&
                (hit.Segments.Count > 0 || now - hit.AtTicks < MissTtlMs))
            {
                _hitTicks = now;
                return hit.Segments;
            }

            if (now < _blockedUntilTicks)
            {
                return [];
            }
        }

        var url = $"{BaseUrl}/media?tmdb_id={tmdbId.ToString(CultureInfo.InvariantCulture)}";
        if (season is > 0 && episode is > 0)
        {
            url += "&season=" + season.Value.ToString(CultureInfo.InvariantCulture) +
                   "&episode=" + episode.Value.ToString(CultureInfo.InvariantCulture);
        }

        url += "&duration_ms=" + durationMs.ToString(CultureInfo.InvariantCulture);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            var trimmedKey = apiKey?.Trim();
            if (!string.IsNullOrEmpty(trimmedKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmedKey);
            }

            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var seconds = ReadResetSeconds(response);
                lock (_gate)
                {
                    _blockedUntilTicks = Environment.TickCount64 + Math.Max(60, seconds) * 1000L;
                }

                return [];
            }

            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var segments = Normalise(Parse(body), durationMs);
            lock (_gate)
            {
                if (_cache.Count >= MaxEntries && _hitTicks > 0)
                {
                    _cache.Clear();
                }

                _cache[key] = new CacheEntry(segments, Environment.TickCount64);
                _hitTicks = Environment.TickCount64;
            }

            return segments;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // TheIntroDB is optional. A failed lookup must never affect playback.
            return [];
        }
    }

    /// <summary>Parses the v4 <c>/media</c> body. Unknown fields are ignored.</summary>
    public static IReadOnlyList<SkipSegment> Parse(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var result = new List<SkipSegment>();
            foreach (var (name, kind) in Kinds)
            {
                if (!root.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var item in array.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var start = ReadNonNegative(item, "start_ms");
                    var end = ReadNonNegative(item, "end_ms");
                    result.Add(new SkipSegment(kind, start ?? 0, end ?? long.MaxValue));
                }
            }

            return result;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Drops mis-timed parts, clamps them into the file and merges overlaps per kind. Credits that
    /// overlap the opening within the first half become part of the intro, so the viewer sees one
    /// skip instead of two for the same seconds.
    /// </summary>
    public static IReadOnlyList<SkipSegment> Normalise(IReadOnlyList<SkipSegment> raw, long durationMs)
    {
        if (durationMs <= 0)
        {
            return [];
        }

        var clean = raw
            .Select(segment => new SkipSegment(
                segment.Kind,
                Math.Clamp(segment.StartMs, 0, durationMs),
                Math.Clamp(segment.EndMs == long.MaxValue ? durationMs : segment.EndMs, 0, durationMs)))
            .Where(segment => segment.EndMs - segment.StartMs >= MinSegmentLengthMs)
            .ToList();

        var intros = MergeOverlaps(clean.Where(segment => segment.Kind == SkipKind.Intro));
        var credits = new List<SkipSegment>();
        foreach (var segment in MergeOverlaps(clean.Where(segment => segment.Kind == SkipKind.Credits)))
        {
            var intro = intros.FirstOrDefault(candidate =>
                segment.StartMs < durationMs / 2 &&
                segment.StartMs < candidate.EndMs &&
                candidate.StartMs < segment.EndMs);
            if (intro is null)
            {
                credits.Add(segment);
                continue;
            }

            intros = intros
                .Select(candidate => ReferenceEquals(candidate, intro)
                    ? candidate with
                    {
                        StartMs = Math.Min(candidate.StartMs, segment.StartMs),
                        EndMs = Math.Max(candidate.EndMs, segment.EndMs),
                    }
                    : candidate)
                .ToList();
        }

        var others = MergeOverlaps(clean.Where(segment => segment.Kind is SkipKind.Recap or SkipKind.Preview));
        return intros.Concat(credits).Concat(others).OrderBy(segment => segment.StartMs).ToList();
    }

    private static IReadOnlyList<SkipSegment> MergeOverlaps(IEnumerable<SkipSegment> segments)
    {
        var result = new List<SkipSegment>();
        foreach (var segment in segments.OrderBy(segment => segment.StartMs))
        {
            if (result.Count > 0 && segment.StartMs <= result[^1].EndMs)
            {
                var last = result[^1];
                result[^1] = last with { EndMs = Math.Max(last.EndMs, segment.EndMs) };
            }
            else
            {
                result.Add(segment);
            }
        }

        return result;
    }

    private static long? ReadNonNegative(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) && number >= 0
            ? number
            : null;

    private static int ReadResetSeconds(HttpResponseMessage response)
    {
        var seconds = new[] { "X-RateLimit-Reset", "X-UsageLimit-Reset", "X-UsageLimit-SpecificMedia-Reset" }
            .Where(response.Headers.Contains)
            .SelectMany(name => response.Headers.GetValues(name))
            .Select(value => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0)
            .DefaultIfEmpty(0)
            .Max();
        return seconds;
    }

    private static readonly (string Name, SkipKind Kind)[] Kinds =
    [
        ("intro", SkipKind.Intro),
        ("recap", SkipKind.Recap),
        ("credits", SkipKind.Credits),
        ("preview", SkipKind.Preview),
    ];

    private sealed record CacheEntry(IReadOnlyList<SkipSegment> Segments, long AtTicks);
}
