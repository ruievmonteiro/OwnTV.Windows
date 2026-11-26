using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using OwnTV.Application.Ports;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Stalker;

namespace OwnTV.Desktop.App;

/// <summary>
/// Read-only provider check behind the playlist's Info sheet. Opening a test never changes the
/// catalog; measuring the connection ceiling is an explicit, cancellable second step.
/// </summary>
public sealed class SourceConnectionTester(
    IChannelQuery channels,
    Func<IPlaybackUrlResolver> playback,
    IEpgSettingsStore epgSettings,
    ISourceConnectionTestStore store,
    HttpClient http)
{
    private const int ProbeBytes = 1024;
    private const int MaxCandidates = 8;
    private static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(120);

    public async Task<SourceTestResult> TestAsync(Source source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Kind.ToLowerInvariant() switch
        {
            "m3u" => await TestM3uAsync(source, ct).ConfigureAwait(false),
            "stalker" => await TestStalkerAsync(source, ct).ConfigureAwait(false),
            _ => new SourceTestResult.Unsupported(source.Kind),
        };
    }

    /// <summary>Measures up to four simultaneous streams, then stores the resulting ceiling.</summary>
    public async Task<ConnectionLimitInfo> MeasureAsync(
        Source source,
        IProgress<ProbeProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var info = await store.LoadAsync(source.Id, ct).ConfigureAwait(false);
        var candidates = await CandidateUrlsAsync(source, ct).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return await PersistAsync(source.Id, info, new ConnectionProbeResult.Unknown(), ct).ConfigureAwait(false);
        }

        var run = new ConnectionProbeRun();
        var held = new List<HeldStream>();
        var nextCandidate = 0;
        var deadline = DateTimeOffset.UtcNow + ProbeBudget;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    run.Finish(run.Confirm());
                }

                if (run.Next() is not ProbeStep.OpenStream open)
                {
                    var finished = (ProbeStep.Finished)run.Next();
                    return await PersistAsync(source.Id, info, finished.Result, ct).ConfigureAwait(false);
                }

                progress?.Report(new ProbeProgress(open.Slot, open.Attempt, ConnectionProbeRun.MaxStreams));
                if (nextCandidate >= candidates.Count)
                {
                    run.Finish(run.Confirm());
                    continue;
                }

                var newcomer = new HeldStream(http, candidates[nextCandidate++]);
                var earlier = held.Where(stream => stream.IsFlowing).ToArray();
                var started = await newcomer.StartAsync(ct).ConfigureAwait(false);
                var outcome = started
                    ? await WatchAsync(newcomer, earlier, ct).ConfigureAwait(false)
                    : ProbeOutcome.NeverStarted;

                if (outcome == ProbeOutcome.Flowing)
                {
                    held.Add(newcomer);
                }
                else
                {
                    newcomer.Dispose();
                    foreach (var stale in held.Where(stream => !stream.IsFlowing).ToArray())
                    {
                        stale.Dispose();
                        held.Remove(stale);
                    }
                }

                run.Record(outcome);
            }
        }
        finally
        {
            foreach (var stream in held)
            {
                stream.Dispose();
            }
        }
    }

    public Task<ConnectionLimitInfo> GetLimitAsync(long sourceId, CancellationToken ct = default) =>
        store.LoadAsync(sourceId, ct);

    public async Task<ConnectionLimitInfo> SetIgnoreAsync(
        long sourceId,
        bool ignore,
        CancellationToken ct = default)
    {
        var info = await store.LoadAsync(sourceId, ct).ConfigureAwait(false);
        var updated = info with { Ignore = ignore };
        await store.SaveAsync(sourceId, updated, ct).ConfigureAwait(false);
        return updated;
    }

    private async Task<IReadOnlyList<string>> CandidateUrlsAsync(Source source, CancellationToken ct)
    {
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var channel in channels.StreamAsync(
                           new ChannelFilter(source.Id, null, null, 64),
                           ct).ConfigureAwait(false))
        {
            if (urls.Count >= MaxCandidates)
            {
                break;
            }

            try
            {
                var resolved = await playback().ResolveAsync(channel, ct).ConfigureAwait(false);
                if (Uri.TryCreate(resolved.Url, UriKind.Absolute, out var uri) &&
                    uri.Scheme is "http" or "https")
                {
                    urls.Add(uri.AbsoluteUri);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                AppLogger.Log($"Could not resolve probe channel {channel.Name}", ex);
            }
        }

        return urls.Take(MaxCandidates).ToArray();
    }

    private async Task<SourceTestResult> TestM3uAsync(Source source, CancellationToken ct)
    {
        var origin = source.ImportOrigin ?? source.Url;
        if (string.IsNullOrWhiteSpace(origin))
        {
            return new SourceTestResult.Unreachable("No playlist origin");
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            // A local file cannot be reached over the network; if it synced, it is fine.
            return File.Exists(origin) ? new SourceTestResult.Ok() : new SourceTestResult.Unreachable("Missing local playlist");
        }

        try
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var head = new byte[ProbeBytes];
            var read = await content.ReadAsync(head, ct).ConfigureAwait(false);
            var text = Encoding.UTF8.GetString(head, 0, read).TrimStart('\uFEFF', ' ', '\n', '\r', '\t');
            return text.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase)
                ? new SourceTestResult.Ok()
                : new SourceTestResult.AuthFailed();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return Classify(ex);
        }
    }

    private async Task<SourceTestResult> TestStalkerAsync(Source source, CancellationToken ct)
    {
        var portal = source.Url ?? source.ImportOrigin;
        if (string.IsNullOrWhiteSpace(portal))
        {
            return new SourceTestResult.AuthFailed();
        }

        var macs = await epgSettings.LoadStalkerMacsAsync(ct).ConfigureAwait(false);
        var key = portal.Trim().TrimEnd('/').ToLowerInvariant();
        var mac = macs.TryGetValue(key, out var remembered) ? remembered : null;
        if (!IsValidMac(mac) || !IsValidPortalUrl(portal))
        {
            return new SourceTestResult.AuthFailed();
        }

        try
        {
            var epg = await epgSettings.LoadAsync(ct).ConfigureAwait(false);
            var options = new StalkerEpgOptions(portal, epg.Token, epg.ChannelMap, epg.StreamTemplate, mac!);
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            using var portalClient = new StalkerPortalClient(options, client);
            var body = await portalClient.GetStringAsync(StalkerUris.BuildAccountInfoUri(portal), ct)
                .ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var js = root.TryGetProperty("js", out var value) ? value : root;
            var status = NonNumericText(js, "status", "account_status");
            var expiry = Text(js, "expires", "expiration", "expire", "expire_date", "expired");
            var max = FirstPositive(js, "max_online", "num_of_devices", "max_connections");
            if (status?.Equals("Expired", StringComparison.OrdinalIgnoreCase) == true)
            {
                return new SourceTestResult.Expired(null);
            }

            return new SourceTestResult.Ok(ExpiryText: expiry, Status: status, MaxConnections: max);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return Classify(ex);
        }
    }

    private async Task<ConnectionLimitInfo> PersistAsync(
        long sourceId,
        ConnectionLimitInfo current,
        ConnectionProbeResult result,
        CancellationToken ct)
    {
        var updated = result is ConnectionProbeResult.Limit limit
            ? current with
            {
                Streams = limit.Streams,
                AtLeast = limit.AtLeast,
                MeasuredAtUtc = DateTimeOffset.UtcNow,
            }
            : current with
            {
                Streams = 0,
                AtLeast = false,
                MeasuredAtUtc = DateTimeOffset.UtcNow,
            };
        await store.SaveAsync(sourceId, updated, ct).ConfigureAwait(false);
        return updated;
    }

    private static async Task<ProbeOutcome> WatchAsync(
        HeldStream newcomer,
        IReadOnlyList<HeldStream> earlier,
        CancellationToken ct)
    {
        var startDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(12);
        while (DateTimeOffset.UtcNow < startDeadline)
        {
            ct.ThrowIfCancellationRequested();
            if (earlier.Any(stream => !stream.IsFlowing))
            {
                return ProbeOutcome.EarlierStreamDied;
            }

            if (newcomer.IsFlowing)
            {
                break;
            }

            if (newcomer.Finished)
            {
                return ProbeOutcome.NeverStarted;
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }

        if (!newcomer.IsFlowing)
        {
            return ProbeOutcome.NeverStarted;
        }

        var settleDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < settleDeadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!newcomer.IsFlowing || earlier.Any(stream => !stream.IsFlowing))
            {
                return ProbeOutcome.EarlierStreamDied;
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }

        return ProbeOutcome.Flowing;
    }

    private static SourceTestResult Classify(Exception ex)
    {
        var status = (ex as HttpRequestException)?.StatusCode;
        var rejected = status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or (HttpStatusCode)513 ||
                       (ex is InvalidOperationException &&
                        ex.Message.Contains("recusou", StringComparison.OrdinalIgnoreCase));
        return rejected
            ? new SourceTestResult.AuthFailed()
            : new SourceTestResult.Unreachable(ex.Message);
    }

    private static bool IsValidMac(string? mac) =>
        mac is not null && System.Text.RegularExpressions.Regex.IsMatch(
            mac.Trim(),
            "^[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){5}$");

    private static bool IsValidPortalUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    private static string? Text(JsonElement element, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        return null;
    }

    private static string? NonNumericText(JsonElement element, params string[] keys)
    {
        var text = Text(element, keys);
        return text is not null && !int.TryParse(text, out _) ? text : null;
    }

    private static int FirstPositive(JsonElement element, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (element.TryGetProperty(key, out var value) &&
                value.ValueKind == JsonValueKind.String &&
                int.TryParse(value.GetString(), out var parsed) &&
                parsed > 0)
            {
                return parsed;
            }
        }

        return 0;
    }

    /// <summary>One held HTTP stream. They stay open until every slot has been judged.</summary>
    private sealed class HeldStream : IDisposable
    {
        private const long FlowingBytes = 32 * 1024;
        private const int ChunkBytes = 8 * 1024;
        private static readonly TimeSpan Starved = TimeSpan.FromSeconds(6);

        private readonly HttpClient _http;
        private readonly string _url;
        private readonly CancellationTokenSource _owns = new();
        private CancellationTokenSource? _linked;
        private readonly List<HttpResponseMessage> _responses = [];
        private long _bytes;
        private DateTimeOffset _lastByte = DateTimeOffset.MinValue;
        private Task? _pump;

        public HeldStream(HttpClient http, string url)
        {
            _http = http;
            _url = url;
        }

        public bool Finished { get; private set; }

        public bool IsFlowing =>
            Interlocked.Read(ref _bytes) >= FlowingBytes &&
            !Finished &&
            DateTimeOffset.UtcNow - _lastByte < Starved;

        public async Task<bool> StartAsync(CancellationToken ct)
        {
            _linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _owns.Token);
            var token = _linked.Token;
            try
            {
                var (stream, head) = await OpenAsync(_url, token).ConfigureAwait(false);
                var target = stream;
                var initial = head;
                var targetUrl = _url;

                // M3U/HLS needs a media segment: follow at most two variants, then a segment.
                for (var hop = 0; hop < 3; hop++)
                {
                    var text = Encoding.UTF8.GetString(initial).TrimStart('\uFEFF', ' ', '\n', '\r', '\t');
                    if (!text.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    var next = VariantUrl(text, targetUrl) ?? SegmentUrl(text, targetUrl);
                    if (next is null)
                    {
                        break;
                    }

                    var (opened, prefix) = await OpenAsync(next, token).ConfigureAwait(false);
                    target = opened;
                    initial = prefix;
                    targetUrl = next;
                }

                _lastByte = DateTimeOffset.UtcNow;
                _pump = PumpAsync(target, initial, token);
                return true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                AppLogger.Log($"Probe stream {_url} did not start", ex);
                Finished = true;
                return false;
            }
        }

        private async Task<(Stream Stream, byte[] Head)> OpenAsync(string url, CancellationToken ct)
        {
            var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            _responses.Add(response);
            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var head = new byte[ProbeBytes];
            var read = await stream.ReadAsync(head, ct).ConfigureAwait(false);
            return (stream, head.AsSpan(0, read).ToArray());
        }

        private async Task PumpAsync(Stream stream, byte[] initial, CancellationToken ct)
        {
            try
            {
                if (initial.Length > 0)
                {
                    Interlocked.Add(ref _bytes, initial.Length);
                    _lastByte = DateTimeOffset.UtcNow;
                }

                var buffer = new byte[ChunkBytes];
                while (!ct.IsCancellationRequested)
                {
                    var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    Interlocked.Add(ref _bytes, read);
                    _lastByte = DateTimeOffset.UtcNow;
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when a slot is abandoned or the sheet is closed.
            }
            catch (Exception ex)
            {
                AppLogger.Log($"Probe stream {_url} stopped", ex);
            }
            finally
            {
                Finished = true;
            }
        }

        private static string? VariantUrl(string playlist, string baseUrl) =>
            FindPlaylistUrl(playlist, baseUrl, "#EXT-X-STREAM-INF");

        private static string? SegmentUrl(string playlist, string baseUrl) =>
            FindPlaylistUrl(playlist, baseUrl, "#EXTINF");

        private static string? FindPlaylistUrl(string playlist, string baseUrl, string marker)
        {
            var lines = playlist.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = 0; i < lines.Length - 1; i++)
            {
                if (!lines[i].StartsWith(marker, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                for (var next = i + 1; next < lines.Length; next++)
                {
                    if (lines[next].StartsWith('#'))
                    {
                        continue;
                    }

                    return Uri.TryCreate(new Uri(baseUrl), lines[next], out var resolved)
                        ? resolved.AbsoluteUri
                        : null;
                }
            }

            return null;
        }

        public void Dispose()
        {
            _owns.Cancel();
            _linked?.Cancel();
            foreach (var response in _responses)
            {
                response.Dispose();
            }

            _responses.Clear();
            _linked?.Dispose();
            _owns.Dispose();
            _ = _pump;
        }
    }
}
