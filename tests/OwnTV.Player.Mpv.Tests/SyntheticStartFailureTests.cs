using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using OwnTV.Application.Ports;
using OwnTV.Core.Ports;

namespace OwnTV.Player.Mpv.Tests;

/// <summary>
/// Start-failure ladder evidence on the real libmpv build (Phase 16.2) against a loopback
/// HTTP server: a 403-refusing panel is retried once identically, then once under the
/// fallback User-Agent (which opens it, teaches the persisted lesson, and the next player
/// instance starts on the fallback); a 404 stays bounded with no UA retry; a stop during
/// the backoff cancels the pending rung. Synthetic WAV only, loopback only.
/// </summary>
public sealed class SyntheticStartFailureTests
{
    private sealed class StateCollector : IObserver<PlaybackState>
    {
        private readonly object _gate = new();
        private PlaybackState? _latest;

        public PlaybackState? Latest
        {
            get { lock (_gate) { return _latest; } }
        }

        public void OnNext(PlaybackState value)
        {
            lock (_gate) { _latest = value; }
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    private sealed class FakeLessonStore : IProviderLessonStore
    {
        private readonly object _gate = new();
        private string? _text;

        public string? Text
        {
            get { lock (_gate) { return _text; } }
        }

        public Task<string?> LoadAsync(CancellationToken ct = default)
        {
            lock (_gate) { return Task.FromResult(_text); }
        }

        public Task SaveAsync(string text, CancellationToken ct = default)
        {
            lock (_gate) { _text = text; }
            return Task.CompletedTask;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string name,
        uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param2);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hwnd);

    private const uint WsPopup = 0x80000000;
    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;

    [Fact]
    public async Task UaRetry403_OpensOnFallback_LearnsLesson_ReopenStartsOnFallback()
    {
        await using var server = await HttpServer.StartAsync(RejectDefaultUa);
        var lessons = new FakeLessonStore();

        await using var rig = await Rig.CreateAsync(lessons);
        await rig.OpenVodAsync(server.Url);
        await rig.WaitForAsync(
            state => state.Position >= TimeSpan.FromSeconds(0.3) && state.Error is null,
            "playback opened on the fallback User-Agent", TimeSpan.FromSeconds(30));

        var requests = server.Requests;
        Assert.True(requests.Count >= 2, $"expected at least the initial + retry requests, got {requests.Count}");
        Assert.Contains("OwnTV/1.0", requests[0].UserAgent);
        Assert.Contains("Mozilla/5.0", requests[^1].UserAgent);
        // Bounded identical repeats before the identity change: at most the original load
        // plus its one capped repeat (plus any mpv-internal probe opens of the same load).
        var beforeFallback = requests.TakeWhile(r => !r.UserAgent.Contains("Mozilla", StringComparison.Ordinal)).Count();
        Assert.True(beforeFallback <= 4, $"too many identical repeats before UA retry: {beforeFallback}");
        Assert.All(requests, r => Assert.Equal("ladder-probe", r.TestHeader));

        // The lesson is persisted through the store seam after the successful open.
        await rig.WaitUntilAsync(() => lessons.Text?.Contains("BLOCKS_DEFAULT_UA", StringComparison.Ordinal) == true,
            "UA lesson persisted", TimeSpan.FromSeconds(10));
        var persistedHost = lessons.Text!;
        Assert.Contains(server.HostKey, persistedHost);

        // Reopen with a fresh player over the same store: the first request already
        // carries the fallback identity (the lesson applied, not re-earned).
        var mark = server.Requests.Count;
        await using var rig2 = await Rig.CreateAsync(lessons);
        await rig2.OpenVodAsync(server.Url);
        await rig2.WaitForAsync(
            state => state.Position >= TimeSpan.FromSeconds(0.3) && state.Error is null,
            "reopened playback starts on the learned fallback", TimeSpan.FromSeconds(30));
        var reopened = server.Requests.Skip(mark).ToArray();
        Assert.NotEmpty(reopened);
        Assert.Contains("Mozilla/5.0", reopened[0].UserAgent);
    }

    [Fact]
    public async Task HardRefusal404_Bounded_NoUaRetry_TerminalError()
    {
        await using var server = await HttpServer.StartAsync(Always404);
        await using var rig = await Rig.CreateAsync(new FakeLessonStore());

        await rig.OpenVodAsync(server.Url);
        await rig.WaitForAsync(state => state.Error is not null, "terminal error", TimeSpan.FromSeconds(30));

        Assert.All(server.Requests, r => Assert.DoesNotContain("Mozilla/5.0", r.UserAgent, StringComparison.Ordinal));
        Assert.All(server.Requests, r => Assert.Equal("ladder-probe", r.TestHeader));
        var countAtError = server.Requests.Count;
        Assert.True(countAtError >= 2, "expected the original load plus the one capped repeat");
        Assert.True(countAtError <= 6, $"identical repeats must stay bounded, got {countAtError}");

        // No loop behind the error panel: the count stays put.
        await Task.Delay(2000, rig.Token);
        Assert.Equal(countAtError, server.Requests.Count);
        Assert.Null(rig.Collector.Latest?.StalledSinceMs);
    }

    [Fact]
    public async Task CancellationDuringBackoff_NoFurtherAttempts()
    {
        await using var server = await HttpServer.StartAsync(Always403);
        await using var rig = await Rig.CreateAsync(new FakeLessonStore());
        rig.SetLadderDelays(fallbackMs: 50, backoffBaseMs: 4000);

        await rig.OpenVodAsync(server.Url);
        await rig.WaitUntilAsync(() => server.Requests.Count >= 1, "first refusal seen", TimeSpan.FromSeconds(20));
        await Task.Delay(500, rig.Token);

        await rig.Player.StopAsync(rig.Token);
        var countAtStop = server.Requests.Count;
        await Task.Delay(4500, rig.Token);
        Assert.Equal(countAtStop, server.Requests.Count);
    }

    // --- loopback HTTP server -----------------------------------------------------------------

    private sealed record RecordedRequest(string UserAgent, string? TestHeader);

    private delegate int HttpPolicy(string userAgent);

    private static int Always403(string userAgent) => 403;
    private static int Always404(string userAgent) => 404;
    private static int RejectDefaultUa(string userAgent) =>
        userAgent.Contains("Mozilla/5.0", StringComparison.Ordinal) ? 200 : 403;

    private sealed class HttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly byte[] _wav;
        private readonly HttpPolicy _policy;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<RecordedRequest> _requests = [];
        private readonly object _gate = new();

        public string Url { get; }
        public string HostKey { get; }

        private HttpServer(TcpListener listener, byte[] wav, HttpPolicy policy, string url)
        {
            _listener = listener;
            _wav = wav;
            _policy = policy;
            Url = url;
            HostKey = new Uri(url).Authority.ToLowerInvariant();
        }

        public IReadOnlyList<RecordedRequest> Requests
        {
            get { lock (_gate) { return _requests.ToArray(); } }
        }

        public static async Task<HttpServer> StartAsync(HttpPolicy policy)
        {
            var wavPath = Rig.EnsureLongWav();
            var wav = await File.ReadAllBytesAsync(wavPath);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = new HttpServer(listener, wav, policy, $"http://127.0.0.1:{port}/synthetic.wav");
            _ = Task.Run(server.AcceptLoopAsync);
            return server;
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
                    var head = await ReadRequestHeadersAsync(stream, _stop.Token).ConfigureAwait(false);
                    var userAgent = HeaderValue(head, "User-Agent") ?? string.Empty;
                    lock (_gate)
                    {
                        _requests.Add(new RecordedRequest(userAgent, HeaderValue(head, "X-Test")));
                    }

                    var status = _policy(userAgent);
                    if (status == 200)
                    {
                        var headers = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nContent-Length: {_wav.Length}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(headers, _stop.Token).ConfigureAwait(false);
                        await stream.WriteAsync(_wav, _stop.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        var reason = status == 404 ? "Not Found" : "Forbidden";
                        var headers = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 {status} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(headers, _stop.Token).ConfigureAwait(false);
                    }

                    await stream.FlushAsync(_stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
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

        private static async Task<string> ReadRequestHeadersAsync(NetworkStream stream, CancellationToken ct)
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

    // --- player rig ---------------------------------------------------------------------------

    private sealed class Rig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(120));
        private nint _parent;
        private nint _child;

        public required MpvPlayer Player { get; init; }
        public required StateCollector Collector { get; init; }
        public CancellationToken Token => _timeout.Token;

        public static Task<Rig> CreateAsync(IProviderLessonStore lessons)
        {
            var mpvDll = FindMpvDll()
                ?? throw new InvalidOperationException("mpv-2.dll build output not found.");
            NativeLibrary.Load(mpvDll);
            EnsureLongWav();
            var parent = CreateWindowEx(0, "STATIC", "ladder-host", WsPopup, 0, 0, 64, 64, 0, 0, 0, 0);
            var child = CreateWindowEx(0, "STATIC", "ladder-mpv", WsChild | WsVisible, 0, 0, 64, 64, parent, 0, 0, 0);
            Assert.True(parent != 0 && child != 0, "window creation failed");
            var player = new MpvPlayer(lessons: lessons) { HostHandle = child };
            var collector = new StateCollector();
            player.State.Subscribe(collector);
            var rig = new Rig
            {
                Player = player,
                Collector = collector,
                _parent = parent,
                _child = child,
            };
            rig.SetLadderDelays(fallbackMs: 50, backoffBaseMs: 50);
            return Task.FromResult(rig);
        }

        public void SetLadderDelays(long fallbackMs, long backoffBaseMs)
        {
            SetField("_ladderFallbackDelayMs", fallbackMs);
            SetField("_ladderBackoffBaseMs", backoffBaseMs);
        }

        private void SetField(string name, object value) =>
            typeof(MpvPlayer)
                .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(Player, value);

        public async Task OpenVodAsync(string url)
        {
            await Player.OpenAsync(
                new PlaybackRequest(url, null, null, null, "synthetic.wav", IsLive: false,
                    HttpHeaders: "X-Test: ladder-probe"),
                Token);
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
                $"Timed out waiting for {what}. Last state: {(Collector.Latest?.ToString() ?? "<none>")} " +
                $"requests={0}");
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

        public async ValueTask DisposeAsync()
        {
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

        internal static string EnsureLongWav()
        {
            var dir = Path.Combine(Path.GetTempPath(), "owntv-buffering");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "synthetic-long.wav");
            if (File.Exists(path))
            {
                return path;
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

            return path;
        }
    }
}
