using System.Net;
using System.Net.Http.Headers;
using OwnTV.Core.Download;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Vod;

/// <summary>
/// HTTP download queue with pause/resume, a sliding rate, a guarded connection ramp and
/// SQLite-backed state. Only one queued item transfers at a time; a single item may open several
/// byte-range connections when the provider allows it.
/// </summary>
public sealed class VodDownloadService : IVodDownloadService, IAsyncDisposable
{
    private const int BufferSize = 64 * 1024;
    private const int ReportIntervalMs = 250;
    private const int MaxTransferAttempts = 3;

    private readonly IVodDownloadStore _store;
    private readonly HttpClient _http;
    private readonly string _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly Dictionary<long, CancellationTokenSource> _active = new();
    private readonly List<VodDownload> _items = [];
    private readonly Dictionary<string, int> _providerCaps = new(StringComparer.OrdinalIgnoreCase);

    public VodDownloadService(IVodDownloadStore store, string directory, HttpClient? http = null)
    {
        _store = store;
        _directory = directory;
        Directory.CreateDirectory(directory);
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public event EventHandler? Changed;

    /// <summary>When true, downloads wait for an active Wi-Fi interface before starting.</summary>
    public bool WifiOnly { get; set; }

    /// <summary>Platform probe supplied by the shell; true means the current link is not Wi-Fi.</summary>
    public Func<bool>? IsMeteredConnection { get; set; }

    public string MeteredError { get; set; } = DownloadErrors.Metered;

    /// <summary>Core's ceiling is eight connections per transfer.</summary>
    public int MaxConnectionsPerDownload { get; set; } = ConnectionRamp.MaxConnections;

    /// <summary>Default per-provider ceiling; individual hosts can override it.</summary>
    public int DefaultProviderCap { get; set; } = 4;

    public IReadOnlyDictionary<string, int> ProviderCaps => _providerCaps;

    public IReadOnlyList<VodDownload> Downloads => _items;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var items = await _store.ListAsync(ct).ConfigureAwait(false);
        _items.Clear();
        _items.AddRange(items);

        // Queued and downloading rows cannot survive a process restart; retry them.
        foreach (var item in _items.Where(i => i.State is VodDownloadState.Queued or VodDownloadState.Downloading).ToArray())
        {
            var queued = item with
            {
                State = VodDownloadState.Queued,
                BytesDone = 0,
                Error = null,
                SpeedBytesPerSec = 0,
                EtaSeconds = null,
                Connections = 1
            };
            await UpdateAsync(queued, ct).ConfigureAwait(false);
            _ = RunAsync(queued);
        }
    }

    public async Task<VodDownload> EnqueueAsync(
        string itemKey,
        string title,
        string url,
        CancellationToken ct = default,
        string? provider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        var safeName = string.Concat(title.Where(ch => !char.IsControl(ch) && ch is not '/' and not '\\' and not ':'))
            .Trim();
        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = "download";
        }

        var target = Path.Combine(_directory, safeName + ".mp4");
        var download = await _store.AddAsync(
            new VodDownload(
                0, itemKey, title, url, target, VodDownloadState.Queued, null, 0, null, 0,
                provider ?? ProviderFor(url), 0, null, 1),
            ct).ConfigureAwait(false);
        _items.Insert(0, download);
        Changed?.Invoke(this, EventArgs.Empty);
        _ = RunAsync(download);
        return download;
    }

    public async Task PauseAsync(long id, CancellationToken ct = default)
    {
        if (_active.TryGetValue(id, out var source))
        {
            source.Cancel();
        }

        var item = _items.FirstOrDefault(i => i.Id == id);
        if (item is not null)
        {
            await UpdateAsync(item with { State = VodDownloadState.Paused, SpeedBytesPerSec = 0, EtaSeconds = null }, ct).ConfigureAwait(false);
        }
    }

    public async Task ResumeAsync(long id, CancellationToken ct = default)
    {
        var item = _items.FirstOrDefault(i => i.Id == id);
        if (item is null)
        {
            return;
        }

        var resume = item with
        {
            State = VodDownloadState.Queued,
            Error = null,
            SpeedBytesPerSec = 0,
            EtaSeconds = null,
            Connections = 1
        };
        await UpdateAsync(resume, ct).ConfigureAwait(false);
        _ = RunAsync(resume);
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        var item = _items.FirstOrDefault(i => i.Id == id);
        if (item is null)
        {
            return;
        }

        if (_active.TryGetValue(id, out var source))
        {
            source.Cancel();
        }

        try
        {
            if (File.Exists(item.TargetPath))
            {
                File.Delete(item.TargetPath);
            }
        }
        catch (IOException)
        {
            // Keep the row so the user can retry cleanup later.
        }

        await _store.DeleteAsync(id, ct).ConfigureAwait(false);
        _items.Remove(item);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task RunAsync(VodDownload download)
    {
        if (WifiOnly && IsMeteredConnection?.Invoke() == true)
        {
            await UpdateAsync(
                download with { State = VodDownloadState.Paused, Error = MeteredError, SpeedBytesPerSec = 0, EtaSeconds = null },
                default).ConfigureAwait(false);
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        var source = new CancellationTokenSource();
        _active[download.Id] = source;
        try
        {
            await TransferAsync(download, source.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            var paused = _items.FirstOrDefault(i => i.Id == download.Id) ?? download;
            await PauseCurrentAsync(paused, paused.BytesDone, paused.Provider ?? string.Empty).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var failed = _items.FirstOrDefault(i => i.Id == download.Id) ?? download;
            await PublishAsync(failed with
            {
                State = VodDownloadState.Failed,
                Error = ex.Message,
                SpeedBytesPerSec = 0,
                EtaSeconds = null,
                Connections = 0
            }).ConfigureAwait(false);
        }
        finally
        {
            _active.Remove(download.Id);
            source.Dispose();
            _gate.Release();
        }
    }

    private async Task TransferAsync(VodDownload download, CancellationToken token)
    {
        var current = await UpdateAsync(download with
        {
            State = VodDownloadState.Downloading,
            Error = null,
            SpeedBytesPerSec = 0,
            EtaSeconds = null,
            Connections = 1
        }, default).ConfigureAwait(false);

        var provider = string.IsNullOrWhiteSpace(current.Provider) ? ProviderFor(current.Url) : current.Provider!;
        var start = current.BytesDone;
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current.Url);
            if (start > 0)
            {
                request.Headers.Range = new RangeHeaderValue(start, null);
            }

            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (DownloadPolicy.IsProviderRefusal((int)response.StatusCode))
            {
                var delay = DownloadPolicy.BackoffSeconds(
                    (int)response.StatusCode,
                    response.Headers.RetryAfter?.Delta?.TotalSeconds is { } seconds ? (int)seconds : null);
                await UpdateAsync(current with
                {
                    State = VodDownloadState.Paused,
                    Error = string.Join(
                        '|',
                        DownloadErrors.Retry,
                        ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        delay.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    SpeedBytesPerSec = 0,
                    EtaSeconds = null,
                    Provider = provider
                }, default).ConfigureAwait(false);

                if (attempt >= MaxTransferAttempts)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false);
                continue;
            }

            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && start > 0)
            {
                start = 0;
            }

            var append = response.StatusCode == HttpStatusCode.PartialContent && start > 0;
            if (start > 0 && response.StatusCode == HttpStatusCode.OK)
            {
                // The server ignored Range: restart instead of appending a second copy.
                start = 0;
                append = false;
            }

            var total = response.Content.Headers.ContentLength + (append ? start : 0);
            var totalBytes = total ?? 0;
            var acceptsRanges = response.Headers.AcceptRanges.Any(value =>
                string.Equals(value, "bytes", StringComparison.OrdinalIgnoreCase));
            var canParallel = acceptsRanges && totalBytes > 0 && totalBytes > start;
            if (!canParallel)
            {
                await StreamSerialAsync(current with { BytesDone = start, Provider = provider }, response, start, totalBytes, provider, token)
                    .ConfigureAwait(false);
                return;
            }

            response.Dispose();
            await StreamRampedAsync(current with { BytesDone = start, Provider = provider }, start, totalBytes, provider, token)
                .ConfigureAwait(false);
            return;
        }
    }

    private async Task StreamSerialAsync(
        VodDownload current,
        HttpResponseMessage response,
        long start,
        long total,
        string provider,
        CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        var fileMode = start > 0 && response.StatusCode == HttpStatusCode.PartialContent
            ? FileMode.Append
            : FileMode.Create;
        await using var file = new FileStream(current.TargetPath, fileMode, FileAccess.Write, FileShare.Read, BufferSize, true);
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[BufferSize];
        var written = start;
        var rate = new TransferRate();
        var lastReport = 0L;

        while (true)
        {
            var read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            written += read;
            var now = Environment.TickCount64;
            if (now - lastReport >= ReportIntervalMs)
            {
                lastReport = now;
                var speed = rate.Sample(now, written);
                await PublishAsync(current with
                {
                    BytesDone = written,
                    BytesTotal = total,
                    SpeedBytesPerSec = speed ?? 0,
                    EtaSeconds = TransferRate.EtaSeconds(total - written, speed),
                    Provider = provider,
                    Connections = 1
                }).ConfigureAwait(false);
            }
        }

        await CompleteAsync(current with { BytesDone = written, BytesTotal = total, Provider = provider }, total).ConfigureAwait(false);
    }

    private async Task StreamRampedAsync(VodDownload current, long start, long total, string provider, CancellationToken token)
    {
        var cap = DownloadPolicy.EffectiveCap(
            MaxConnectionsPerDownload,
            _providerCaps.TryGetValue(provider, out var configured) ? configured : DefaultProviderCap);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var rate = new TransferRate();
        var ramp = new ConnectionRamp();
        var state = new TransferState(start);
        var segments = new List<Segment> { new(start, total - 1) };

        await using (var initial = new FileStream(current.TargetPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite, BufferSize, true))
        {
            initial.SetLength(total);
        }

        segments[0].Task = DownloadSegmentAsync(segments[0], current, total, provider, state, linked.Token);

        try
        {
            while (true)
            {
                var pending = segments.Where(segment => segment.Task is { IsCompleted: false }).ToArray();
                if (pending.Length == 0)
                {
                    break;
                }

                var tick = Task.Delay(250, CancellationToken.None);
                var finished = await Task.WhenAny(pending.Select(segment => segment.Task!).Append(tick)).ConfigureAwait(false);
                if (finished != tick)
                {
                    await finished.ConfigureAwait(false);
                }

                var active = segments.Count(segment => segment.Task is { IsCompleted: false });
                Volatile.Write(ref state.Connections, active);
                var now = Environment.TickCount64;
                var speed = rate.Sample(now, start + Interlocked.Read(ref state.Transferred));
                if (active > 0 && ramp.ShouldAdd(active, cap, speed))
                {
                    var split = segments
                        .Where(segment => segment.End > segment.Position)
                        .OrderByDescending(segment => segment.End - segment.Position)
                        .FirstOrDefault();
                    if (split is not null)
                    {
                        var middle = split.Position + (split.End - split.Position) / 2;
                        if (middle > split.Position && middle <= split.End)
                        {
                            var end = split.End;
                            split.End = middle - 1;
                            var added = new Segment(middle, end);
                            segments.Add(added);
                            Volatile.Write(ref state.Connections, active + 1);
                            added.Task = DownloadSegmentAsync(added, current, total, provider, state, linked.Token);
                        }
                    }
                }
            }

            var bytes = start + Interlocked.Read(ref state.Transferred);
            await CompleteAsync(current with { BytesDone = bytes, BytesTotal = total, Provider = provider }, total).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            linked.Cancel();
            await PauseCurrentAsync(current, start + Interlocked.Read(ref state.Transferred), provider).ConfigureAwait(false);
            throw;
        }
        catch
        {
            linked.Cancel();
            throw;
        }
    }

    private async Task DownloadSegmentAsync(
        Segment segment,
        VodDownload current,
        long total,
        string provider,
        TransferState state,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, current.Url);
        request.Headers.Range = new RangeHeaderValue(segment.Position, segment.End);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            if (DownloadPolicy.IsProviderRefusal((int)response.StatusCode))
            {
                throw new InvalidOperationException(string.Join(
                    '|',
                    DownloadErrors.ConnectionRefusal,
                    ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }

            throw new IOException(DownloadErrors.NoRanges);
        }

        await using var file = new FileStream(
            current.TargetPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, BufferSize, true);
        file.Seek(segment.Position, SeekOrigin.Begin);
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[BufferSize];
        while (segment.Position <= segment.End)
        {
            var wanted = (int)Math.Min(buffer.Length, segment.End - segment.Position + 1);
            var read = await input.ReadAsync(buffer.AsMemory(0, wanted), token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            segment.Position += read;
            Interlocked.Add(ref state.Transferred, read);

            var now = Environment.TickCount64;
            var previous = Interlocked.Read(ref state.LastReportMs);
            if (now - previous >= ReportIntervalMs &&
                Interlocked.CompareExchange(ref state.LastReportMs, now, previous) == previous)
            {
                var bytes = current.BytesDone + Interlocked.Read(ref state.Transferred);
                var speed = state.Rate.Sample(now, bytes);
                await PublishAsync(current with
                {
                    BytesDone = bytes,
                    BytesTotal = total,
                    SpeedBytesPerSec = speed ?? 0,
                    EtaSeconds = TransferRate.EtaSeconds(total - bytes, speed),
                    Provider = provider,
                    Connections = state.Connections
                }).ConfigureAwait(false);
            }
        }
    }

    private async Task PublishAsync(VodDownload download) =>
        await UpdateAsync(download, default).ConfigureAwait(false);

    private async Task CompleteAsync(VodDownload download, long? total)
    {
        await PublishAsync(download with
        {
            State = VodDownloadState.Completed,
            BytesTotal = total,
            SpeedBytesPerSec = 0,
            EtaSeconds = 0,
            Connections = 0
        }).ConfigureAwait(false);
    }

    private async Task PauseCurrentAsync(VodDownload current, long bytes, string provider)
    {
        var item = _items.FirstOrDefault(i => i.Id == current.Id) ?? current;
        await PublishAsync(item with
        {
            State = VodDownloadState.Paused,
            BytesDone = bytes,
            Provider = provider,
            SpeedBytesPerSec = 0,
            EtaSeconds = null,
            Connections = 0
        }).ConfigureAwait(false);
    }

    private async Task<VodDownload> UpdateAsync(VodDownload download, CancellationToken ct)
    {
        await _stateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _store.UpdateAsync(download, ct).ConfigureAwait(false);
            var index = _items.FindIndex(i => i.Id == download.Id);
            if (index >= 0)
            {
                _items[index] = download;
            }

            Changed?.Invoke(this, EventArgs.Empty);
            return download;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private string ProviderFor(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "unknown";
        }

        return string.IsNullOrWhiteSpace(uri.Host) ? "unknown" : uri.Host;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var source in _active.Values)
        {
            source.Cancel();
            source.Dispose();
        }

        _active.Clear();
        _http.Dispose();
        _gate.Dispose();
        _stateGate.Dispose();
    }

    private sealed class Segment(long start, long end)
    {
        public long Position { get; set; } = start;

        public long End { get; set; } = end;

        public Task? Task { get; set; }
    }

    private sealed class TransferState(long start)
    {
        public long Transferred;

        public long LastReportMs;

        public int Connections = 1;

        public readonly TransferRate Rate = new();

        public long Start { get; } = start;
    }
}
