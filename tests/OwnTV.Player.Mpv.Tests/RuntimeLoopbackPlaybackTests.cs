using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using OwnTV.Application.Ports;

namespace OwnTV.Player.Mpv.Tests;

/// <summary>
/// Phase 17.1 runtime observations: real libmpv over real loopback HTTP sockets with a
/// scriptable server (normal / drip / hold / premature EOF / status sequences / HLS alt
/// format). Observations are appended to %TEMP%\owntv-17-runtime\observations.txt for the
/// phase report. Synthetic WAV only; loopback only; bounded waits everywhere.
/// </summary>
public sealed class RuntimeLoopbackPlaybackTests
{
    private sealed class HistoryCollector : IObserver<PlaybackState>
    {
        private readonly object _gate = new();
        private readonly List<PlaybackState> _history = [];
        private PlaybackState? _latest;

        public PlaybackState? Latest
        {
            get { lock (_gate) { return _latest; } }
        }

        public bool AnyBuffering
        {
            get { lock (_gate) { return _history.Any(s => s.IsBuffering); } }
        }

        public void OnNext(PlaybackState value)
        {
            lock (_gate)
            {
                _latest = value;
                _history.Add(value);
            }
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    private sealed record RecordedRequest(string Method, string Path, string UserAgent, string? TestHeader);

    /// <summary>Scriptable loopback server: the handler owns the response bytes per request.</summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<RecordedRequest, NetworkStream, CancellationToken, Task> _handler;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<RecordedRequest> _requests = [];
        private readonly object _gate = new();

        public string BaseUrl { get; }

        private LoopbackServer(TcpListener listener,
            Func<RecordedRequest, NetworkStream, CancellationToken, Task> handler)
        {
            _listener = listener;
            _handler = handler;
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        }

        public static LoopbackServer Start(Func<RecordedRequest, NetworkStream, CancellationToken, Task> handler)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var server = new LoopbackServer(listener, handler);
            _ = Task.Run(server.AcceptLoopAsync);
            return server;
        }

        public IReadOnlyList<RecordedRequest> Requests
        {
            get { lock (_gate) { return _requests.ToArray(); } }
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var head = await ReadHeadersAsync(stream, _stop.Token).ConfigureAwait(false);
                    var request = new RecordedRequest(
                        FirstLineWord(head), PathOnly(head),
                        HeaderValue(head, "User-Agent") ?? string.Empty,
                        HeaderValue(head, "X-Test"));
                    lock (_gate) { _requests.Add(request); }
                    await _handler(request, stream, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
        }

        private static string FirstLineWord(string head) =>
            head.Split('\n', 2)[0].Split(' ', 2)[0].Trim();

        private static string PathOnly(string head)
        {
            var line = head.Split('\n', 2)[0].Trim();
            var parts = line.Split(' ');
            return parts.Length >= 2 ? parts[1] : line;
        }

        private static string? HeaderValue(string headers, string name)
        {
            foreach (var line in headers.Split("\r\n"))
            {
                var sep = line.IndexOf(':');
                if (sep > 0 && string.Equals(line[..sep].Trim(), name, StringComparison.OrdinalIgnoreCase))
                {
                    return line[(sep + 1)..].Trim();
                }
            }

            return null;
        }

        private static async Task<string> ReadHeadersAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new byte[8192];
            var read = 0;
            while (read < buffer.Length)
            {
                var chunk = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
                if (chunk == 0)
                {
                    break;
                }

                read += chunk;
                var text = Encoding.ASCII.GetString(buffer, 0, read);
                if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    return text;
                }
            }

            return Encoding.ASCII.GetString(buffer, 0, read);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            _stop.Dispose();
        }
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string reason,
        byte[] body, string contentType, CancellationToken ct, long? contentLengthOverride = null)
    {
        var headers = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\n" +
            $"Content-Length: {contentLengthOverride ?? body.Length}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(headers, ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void Observe(string scenario, string detail)
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "owntv-17-runtime");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "observations.txt"),
                $"{DateTimeOffset.UtcNow:o} [{scenario}] {detail}\n");
        }
        catch
        {
            // Observation log is best-effort evidence, never a test failure source.
        }
    }

    private static byte[] Wav() => Rig.LoadWavBytes();

    // --- scenarios ----------------------------------------------------------------------------

    [Fact]
    public async Task NormalLifecycle_OverLoopbackHttp()
    {
        var wav = Wav();
        await using var server = LoopbackServer.Start(async (req, stream, ct) =>
            await WriteResponseAsync(stream, 200, "OK", wav, "audio/wav", ct));
        await using var rig = await Rig.CreateAsync();

        await rig.OpenAsync(new PlaybackRequest($"{server.BaseUrl}/movie.wav", null, null, null, "movie.wav", IsLive: false));
        var playing = await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(0.3) && s.Error is null, "playing over HTTP");
        Observe("normal", $"playing pos={playing.Position} dur={playing.Duration} buffering={rig.Collector.AnyBuffering}");

        await rig.Player.SetPausedAsync(true, rig.Token);
        var paused = await rig.WaitForAsync(s => s.IsPaused, "paused");
        await Task.Delay(600, rig.Token);
        Assert.True(rig.Collector.Latest!.Position <= paused.Position + TimeSpan.FromSeconds(0.5),
            "position advanced while paused over HTTP");

        await rig.Player.SetPausedAsync(false, rig.Token);
        await rig.WaitForAsync(s => !s.IsPaused && s.Position > paused.Position, "resumed");

        await rig.Player.SeekToAsync(10, rig.Token);
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(9.5), "seek to 10s over HTTP");

        await rig.Player.StopAsync(rig.Token);
        await rig.WaitForAsync(s => !s.IsPlaying, "stopped settles", TimeSpan.FromSeconds(10));
        Observe("normal", $"stopped cleanly; requests={server.Requests.Count}");
    }

    [Fact]
    public async Task Buffering_Hold_StallFiresAndResumesOnRelease()
    {
        var wav = Wav();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = LoopbackServer.Start(async (req, stream, ct) =>
        {
            var headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nContent-Length: {wav.Length}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, ct).ConfigureAwait(false);
            var head = Math.Min(wav.Length, 250_000);
            await stream.WriteAsync(wav.AsMemory(0, head), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            // Hold the body completely after the head: the demuxer cache drains over
            // ~4s of audio and the position genuinely freezes (a slow drip would keep
            // advancing it in bursts below every progress threshold).
            await released.Task.WaitAsync(ct).ConfigureAwait(false);
            await stream.WriteAsync(wav.AsMemory(head), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        });
        await using var rig = await Rig.CreateAsync();
        rig.SetStallThresholdMs(800);

        await rig.OpenAsync(new PlaybackRequest($"{server.BaseUrl}/movie.wav", null, null, null, "movie.wav", IsLive: false));
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(0.3), "initial progress over hold");
        var stalled = await rig.WaitForAsync(s => s.StalledSinceMs is not null, "stall verdict over hold",
            TimeSpan.FromSeconds(40));
        var bufferingSeen = rig.Collector.AnyBuffering;
        Observe("buffering-hold",
            $"stall fired: StalledSinceMs={stalled.StalledSinceMs} stallState.IsBuffering={stalled.IsBuffering} " +
            $"anyIsBufferingInHistory={bufferingSeen} pos={stalled.Position}");

        released.TrySetResult();
        await rig.WaitForAsync(
            s => s.StalledSinceMs is null && s.Position > stalled.Position,
            "progress resumes after hold release", TimeSpan.FromSeconds(30));
        Observe("buffering-hold", "progress resumed after release; stall cleared");
    }

    [Fact]
    public async Task Watchdog_UserPauseDuringHold_NoStall_ResumeThenStallFires()
    {
        var wav = Wav();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = LoopbackServer.Start(async (req, stream, ct) =>
        {
            var headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nContent-Length: {wav.Length}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, ct).ConfigureAwait(false);
            var head = Math.Min(wav.Length, 250_000);
            await stream.WriteAsync(wav.AsMemory(0, head), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            await stream.WriteAsync(wav.AsMemory(head), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        });
        await using var rig = await Rig.CreateAsync();
        rig.SetStallThresholdMs(800);

        await rig.OpenAsync(new PlaybackRequest($"{server.BaseUrl}/movie.wav", null, null, null, "movie.wav", IsLive: false));
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(0.3), "initial progress over hold");

        // Pause inside the would-be stall window: past the threshold, still no verdict.
        await rig.Player.SetPausedAsync(true, rig.Token);
        await rig.WaitForAsync(s => s.IsPaused, "paused during hold");
        await Task.Delay(2000, rig.Token);
        Assert.Null(rig.Collector.Latest?.StalledSinceMs);
        Observe("watchdog-pause", "no stall verdict while user-paused during hold (2s > 800ms threshold)");

        await rig.Player.SetPausedAsync(false, rig.Token);
        var stalled = await rig.WaitForAsync(s => s.StalledSinceMs is not null, "stall fires after resume",
            TimeSpan.FromSeconds(40));
        Observe("watchdog-pause", $"stall fired after resume; buffering={stalled.IsBuffering}");

        // Stop during the stall wins over any pending engine work.
        await rig.Player.StopAsync(rig.Token);
        await rig.WaitForAsync(s => !s.IsPlaying, "stopped during stall", TimeSpan.FromSeconds(10));
        Assert.Null(rig.Collector.Latest?.StalledSinceMs);
        var countAtStop = server.Requests.Count;
        await Task.Delay(1200, rig.Token);
        Assert.Equal(countAtStop, server.Requests.Count);
        Observe("watchdog-pause", $"stop during stall settled; requests stable at {countAtStop}");
    }

    [Fact]
    public async Task Buffering_CacheEnabled_Hold_ObservesPausedForCache()
    {
        // Variant of the hold scenario with the demuxer cache enabled (balanced latency):
        // establishes whether paused-for-cache asserts at all on this build once mpv has
        // a cache to starve, or whether only the position-freeze stall ever fires.
        var wav = Wav();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = LoopbackServer.Start(async (req, stream, ct) =>
        {
            var headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nContent-Length: {wav.Length}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, ct).ConfigureAwait(false);
            var head = Math.Min(wav.Length, 250_000);
            await stream.WriteAsync(wav.AsMemory(0, head), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            await stream.WriteAsync(wav.AsMemory(head), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        });
        await using var rig = await Rig.CreateAsync();
        rig.SetStallThresholdMs(800);
        await rig.Player.ApplySettingsAsync(
            PlayerSettings.Default with { LatencyProfile = "balanced" }, rig.Token);

        await rig.OpenAsync(new PlaybackRequest($"{server.BaseUrl}/movie.wav", null, null, null, "movie.wav", IsLive: false));
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(0.3), "initial progress (cache on)");
        var stalled = await rig.WaitForAsync(s => s.StalledSinceMs is not null, "stall verdict (cache on)",
            TimeSpan.FromSeconds(40));
        Observe("buffering-cache-on",
            $"stall fired: state.IsBuffering={stalled.IsBuffering} anyIsBufferingInHistory={rig.Collector.AnyBuffering} pos={stalled.Position}");

        release.TrySetResult();
        await rig.WaitForAsync(s => s.StalledSinceMs is null && s.Position > stalled.Position,
            "progress resumes after release (cache on)", TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Ladder_500TwiceThen200_PlaysWithBoundedRetries()
    {
        var wav = Wav();
        var hits = 0;
        await using var server = LoopbackServer.Start(async (req, stream, ct) =>
        {
            if (Interlocked.Increment(ref hits) <= 2)
            {
                await WriteResponseAsync(stream, 500, "Internal Server Error", [], "text/plain", ct);
            }
            else
            {
                await WriteResponseAsync(stream, 200, "OK", wav, "audio/wav", ct);
            }
        });
        await using var rig = await Rig.CreateAsync();
        rig.SetLadderDelays(fallbackMs: 50, backoffBaseMs: 50);

        await rig.OpenAsync(new PlaybackRequest($"{server.BaseUrl}/movie.wav", null, null, null, "movie.wav", IsLive: false));
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(0.3) && s.Error is null,
            "playing after two 500s", TimeSpan.FromSeconds(30));
        Assert.True(server.Requests.Count >= 3, $"expected >=3 requests (orig+2 retries), got {server.Requests.Count}");
        Assert.All(server.Requests, r => Assert.DoesNotContain("Mozilla/5.0", r.UserAgent, StringComparison.Ordinal));
        Observe("ladder-500", $"played after 500s; requests={server.Requests.Count} paths={string.Join(",", server.Requests.Select(r => r.Path))}");
    }

    [Fact]
    public async Task Ladder_PrematureEof_SettlesBoundedNoHang()
    {
        var wav = Wav();
        await using var server = LoopbackServer.Start(async (req, stream, ct) =>
        {
            var part = wav.AsMemory(0, Math.Min(wav.Length, 100_000)).ToArray();
            await WriteResponseAsync(stream, 200, "OK", part, "audio/wav", ct, contentLengthOverride: wav.Length);
            // handler returns -> socket closes with Content-Length unfulfilled (premature EOF)
        });
        await using var rig = await Rig.CreateAsync();
        rig.SetLadderDelays(fallbackMs: 50, backoffBaseMs: 50);

        await rig.OpenAsync(new PlaybackRequest($"{server.BaseUrl}/movie.wav", null, null, null, "movie.wav", IsLive: false));
        var settled = await rig.WaitForAsync(
            s => s.EndReached || s.Error is not null, "premature EOF settles", TimeSpan.FromSeconds(40));
        Observe("premature-eof", $"settled EndReached={settled.EndReached} Error={settled.Error} pos={settled.Position}; requests={server.Requests.Count}");
        var count = server.Requests.Count;
        await Task.Delay(1500, rig.Token);
        Assert.Equal(count, server.Requests.Count);
        Assert.True(count <= 6, $"premature EOF must stay bounded, got {count} requests");
    }

    [Fact]
    public async Task Ladder_AltFormat_TsGarbageThenM3u8PlaylistPlays()
    {
        var wav = Wav();
        await using var server = LoopbackServer.Start(async (req, stream, ct) =>
        {
            if (req.Path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(stream, 200, "OK",
                    Encoding.ASCII.GetBytes("this is not media at all, just text bytes padding padding padding"),
                    "video/mp2t", ct);
            }
            else if (req.Path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var playlist = Encoding.ASCII.GetBytes(
                    "#EXTM3U\n#EXT-X-TARGETDURATION:30\n#EXTINF:30.0,\nseg.wav\n#EXT-X-ENDLIST\n");
                await WriteResponseAsync(stream, 200, "OK", playlist, "application/vnd.apple.mpegurl", ct);
            }
            else
            {
                await WriteResponseAsync(stream, 200, "OK", wav, "audio/wav", ct);
            }
        });
        await using var rig = await Rig.CreateAsync();
        rig.SetLadderDelays(fallbackMs: 50, backoffBaseMs: 50);

        await rig.OpenAsync(new PlaybackRequest(
            $"{server.BaseUrl}/live/channel.ts", null, null, null, "channel.ts", IsLive: true));
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(0.3) && s.Error is null,
            "playing via .m3u8 alt format", TimeSpan.FromSeconds(40));
        var paths = server.Requests.Select(r => r.Path).ToArray();
        Observe("ladder-alt", $"played via alt format; paths={string.Join(",", paths)}");
        Assert.Contains(paths, p => p.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(paths, p => p.EndsWith(".ts", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Lifecycle_RapidSwapAndDisposeDuringRecovery_NoHangThreadCounts()
    {
        var wav = Wav();
        var hits = 0;
        await using var server = LoopbackServer.Start(async (req, stream, ct) =>
        {
            if (req.Path.Contains("bad", StringComparison.Ordinal))
            {
                await WriteResponseAsync(stream, 404, "Not Found", [], "text/plain", ct);
            }
            else if (Interlocked.Increment(ref hits) is 1 or 3)
            {
                await WriteResponseAsync(stream, 403, "Forbidden", [], "text/plain", ct);
            }
            else
            {
                await WriteResponseAsync(stream, 200, "OK", wav, "audio/wav", ct);
            }
        });

        var threadsBefore = Process.GetCurrentProcess().Threads.Count;
        await using var rig = await Rig.CreateAsync();
        rig.SetLadderDelays(fallbackMs: 50, backoffBaseMs: 4000);

        // Rapid A(bad 404) -> B(good): B must win and play without A error surfacing.
        var openA = rig.Player.OpenAsync(new PlaybackRequest(
            $"{server.BaseUrl}/bad.wav", null, null, null, "bad.wav", IsLive: false), rig.Token);
        await rig.OpenAsync(new PlaybackRequest($"{server.BaseUrl}/good.wav", null, null, null, "good.wav", IsLive: false));
        try { await openA; } catch (OperationCanceledException) { }
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(0.3) && s.Error is null, "B playing after rapid swap");
        await Task.Delay(800, rig.Token);
        Assert.Null(rig.Collector.Latest?.Error);

        // Dispose during a pending ladder backoff: reopening good.wav hits the scripted
        // 403 again (hit 3), arming the 4s auto-retry backoff; dispose lands inside it.
        var requestsBefore = server.Requests.Count;
        var pending = rig.Player.OpenAsync(new PlaybackRequest(
            $"{server.BaseUrl}/good.wav", null, null, null, "good.wav", IsLive: false), rig.Token);
        await rig.WaitUntilAsync(() => server.Requests.Count > requestsBefore, "ladder request seen", TimeSpan.FromSeconds(15));
        var sw = Stopwatch.StartNew();
        rig.Player.Dispose();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"dispose during ladder backoff took {sw.Elapsed}");
        try { await pending; } catch (Exception) { /* disposed player: any terminal outcome is fine */ }
        var threadsAfter = Process.GetCurrentProcess().Threads.Count;
        Observe("lifecycle", $"rapid swap ok; dispose {sw.ElapsedMilliseconds}ms; threads before={threadsBefore} after={threadsAfter} delta={threadsAfter - threadsBefore}");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
    }

    // --- rig -----------------------------------------------------------------------------------

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string name,
        uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param2);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hwnd);

    private const uint WsPopup = 0x80000000;
    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;

    private sealed class Rig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(150));
        private nint _parent;
        private nint _child;
        private bool _disposed;

        public required MpvPlayer Player { get; init; }
        public required HistoryCollector Collector { get; init; }
        public CancellationToken Token => _timeout.Token;

        public static Task<Rig> CreateAsync()
        {
            var mpvDll = FindMpvDll()
                ?? throw new InvalidOperationException("mpv-2.dll build output not found.");
            NativeLibrary.Load(mpvDll);
            EnsureLongWav();
            var parent = CreateWindowEx(0, "STATIC", "runtime17-host", WsPopup, 0, 0, 64, 64, 0, 0, 0, 0);
            var child = CreateWindowEx(0, "STATIC", "runtime17-mpv", WsChild | WsVisible, 0, 0, 64, 64, parent, 0, 0, 0);
            Assert.True(parent != 0 && child != 0, "window creation failed");
            var player = new MpvPlayer { HostHandle = child };
            var collector = new HistoryCollector();
            player.State.Subscribe(collector);
            return Task.FromResult(new Rig
            {
                Player = player,
                Collector = collector,
                _parent = parent,
                _child = child,
            });
        }

        public void SetStallThresholdMs(long thresholdMs) => SetField("_stallThresholdMs", thresholdMs);

        public void SetLadderDelays(long fallbackMs, long backoffBaseMs)
        {
            SetField("_ladderFallbackDelayMs", fallbackMs);
            SetField("_ladderBackoffBaseMs", backoffBaseMs);
        }

        private void SetField(string name, object value) =>
            typeof(MpvPlayer)
                .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(Player, value);

        public async Task OpenAsync(PlaybackRequest request)
        {
            await Player.OpenAsync(request, Token);
        }

        public async Task<PlaybackState> WaitForAsync(
            Func<PlaybackState, bool> predicate, string what, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
            while (DateTime.UtcNow < deadline)
            {
                var latest = Collector.Latest;
                if (latest is not null && predicate(latest))
                {
                    return latest;
                }

                await Task.Delay(100, Token);
            }

            throw new TimeoutException(
                $"Timed out waiting for {what}. Last state: {(Collector.Latest?.ToString() ?? "<none>")}");
        }

        public async Task WaitUntilAsync(Func<bool> predicate, string what, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (predicate())
                {
                    return;
                }

                await Task.Delay(100, Token);
            }

            throw new TimeoutException($"Timed out waiting for {what}.");
        }

        public static byte[] LoadWavBytes()
        {
            EnsureLongWav();
            return File.ReadAllBytes(Path.Combine(Path.GetTempPath(), "owntv-buffering", "synthetic-long.wav"));
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Player.Dispose();
            _timeout.Dispose();
            if (_child != 0) { DestroyWindow(_child); }
            if (_parent != 0) { DestroyWindow(_parent); }
            await Task.CompletedTask;
        }

        private static string? FindMpvDll()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OwnTV.Windows.sln")))
            {
                dir = dir.Parent;
            }

            return dir is null
                ? null
                : new[]
                {
                    "src/OwnTV.Desktop.App/bin/Debug/net10.0-windows/mpv-2.dll",
                    "src/OwnTV.Desktop.App/bin/Release/net10.0-windows/mpv-2.dll",
                    "src/OwnTV.Desktop.App/bin/Debug/net10.0-windows/win-x64/mpv-2.dll",
                    "src/OwnTV.Desktop.App/bin/Release/net10.0-windows/win-x64/mpv-2.dll",
                }.Select(c => Path.Combine(dir.FullName, c)).FirstOrDefault(File.Exists);
        }

        private static void EnsureLongWav()
        {
            var dir = Path.Combine(Path.GetTempPath(), "owntv-buffering");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "synthetic-long.wav");
            if (File.Exists(path))
            {
                return;
            }

            const int sampleRate = 8000;
            const int seconds = 30;
            var samples = sampleRate * seconds;
            using var stream = File.Create(path);
            using var writer = new BinaryWriter(stream);
            var dataBytes = samples * 2;
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + dataBytes);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(sampleRate);
            writer.Write(sampleRate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(dataBytes);
            for (var i = 0; i < samples; i++)
            {
                writer.Write((short)(12000 * Math.Sin(2 * Math.PI * 440 * i / sampleRate)));
            }
        }
    }
}
