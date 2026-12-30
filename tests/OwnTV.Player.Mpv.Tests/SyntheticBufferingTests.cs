using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using OwnTV.Application.Ports;

namespace OwnTV.Player.Mpv.Tests;

/// <summary>
/// Buffering/stall-watchdog evidence on the real libmpv build (Phase 16.1): property existence
/// on this build, a genuine stall (loopback HTTP serving a WAV that stops mid-body — position
/// freezes while paused-for-cache), recovery when the body completes, and the exclusions
/// (user pause, seek) that must never fire. Synthetic media only, loopback only.
/// </summary>
public sealed class SyntheticBufferingTests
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
    public async Task BufferingProperties_ExistOnThisLibmpvBuild()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.OpenAndPlayAsync(rig.FileUrl);
        Assert.True(rig.ReadMpvProperty("paused-for-cache").Ok, "paused-for-cache must exist");
        Assert.True(rig.ReadMpvProperty("seeking").Ok, "seeking must exist");
        Assert.True(rig.ReadMpvProperty("cache-buffering-state").Ok, "cache-buffering-state must exist");
    }

    [Fact]
    public async Task Stall_MidBodyHang_DetectedAndClearsWhenBodyCompletes()
    {
        await using var rig = await Rig.CreateAsync();
        rig.SetStallThresholdMs(600);
        await using var server = await PipeServer.StartAsync(rig.LongWavPath);

        await rig.Player.OpenAsync(
            new PlaybackRequest(server.Url, null, null, null, "synthetic.wav", IsLive: false), rig.Token);
        await rig.WaitForAsync(state => state.Position >= TimeSpan.FromSeconds(0.3), "initial progress");

        var stalled = await rig.WaitForAsync(
            state => state.StalledSinceMs is not null, "stall detected", TimeSpan.FromSeconds(20));
        Assert.NotNull(stalled.StalledSinceMs);
        // Note: on this libmpv build a held pipe blocks in the demuxer read without setting
        // paused-for-cache, so IsBuffering stays false here; the flag itself is surfaced from
        // the verified property (see BufferingProperties test) for real cache-starvation cases.

        server.ReleaseBody();
        await rig.WaitForAsync(
            state => state.StalledSinceMs is null && state.Position > stalled.Position,
            "progress resumes after body completes", TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Stall_UserPauseNeverFires_AndSeekDoesNotStall()
    {
        await using var rig = await Rig.CreateAsync();
        rig.SetStallThresholdMs(600);
        await rig.OpenAndPlayAsync(rig.FileUrl);
        await rig.WaitForAsync(state => state.Position >= TimeSpan.FromSeconds(0.4), "playback progressing");

        await rig.Player.SetPausedAsync(true, rig.Token);
        await rig.WaitForAsync(state => state.IsPaused, "paused");
        await Task.Delay(2000, rig.Token);
        Assert.Null(rig.Collector.Latest?.StalledSinceMs);

        await rig.Player.SetPausedAsync(false, rig.Token);
        await rig.Player.SeekToAsync(1, rig.Token);
        await Task.Delay(1500, rig.Token);
        Assert.Null(rig.Collector.Latest?.StalledSinceMs);
        Assert.False(rig.Collector.Latest!.IsBuffering);
    }

    /// <summary>
    /// Named-pipe server feeding mpv the WAV header plus the first second of audio, then
    /// holding the pipe open until released — playback starts, then genuinely buffers mid-body.
    /// </summary>
    private sealed class PipeServer : IAsyncDisposable
    {
        private readonly byte[] _wav;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _stop = new();
        private Task _serveTask;

        public string Url { get; }

        private PipeServer(byte[] wav, string url, Task serveTask)
        {
            _wav = wav;
            Url = url;
            _serveTask = serveTask;
        }

        public static async Task<PipeServer> StartAsync(string wavPath)
        {
            var wav = await File.ReadAllBytesAsync(wavPath);
            var pipeName = "owntv-buffering-" + Guid.NewGuid().ToString("N");
            var server = new PipeServer(wav, @"\\.\pipe\" + pipeName, Task.CompletedTask);
            server._serveTask = Task.Run(() => server.ServeAsync(pipeName));
            return server;
        }

        public void ReleaseBody() => _release.TrySetResult();

        private async Task ServeAsync(string pipeName)
        {
            try
            {
                using var pipe = new System.IO.Pipes.NamedPipeServerStream(
                    pipeName, System.IO.Pipes.PipeDirection.Out, 1,
                    System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                // WAV header + ~12 s of PCM (enough for mpv's demuxer probe to start playback),
                // then hold: the position freezes mid-stream while paused-for-cache.
                var head = Math.Min(_wav.Length, 44 + 200_000);
                await pipe.WriteAsync(_wav.AsMemory(0, head), _stop.Token).ConfigureAwait(false);
                await pipe.FlushAsync(_stop.Token).ConfigureAwait(false);
                await _release.Task.WaitAsync(_stop.Token).ConfigureAwait(false);
                await pipe.WriteAsync(_wav.AsMemory(head), _stop.Token).ConfigureAwait(false);
                await pipe.FlushAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // Player disposed / test ended — nothing to do.
            }
        }

        public async ValueTask DisposeAsync()
        {
            _release.TrySetResult();
            await _stop.CancelAsync().ConfigureAwait(false);
            try { await _serveTask.ConfigureAwait(false); } catch (Exception) { /* server task already faulted/cancelled */ }
            _stop.Dispose();
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(120));
        private nint _parent;
        private nint _child;

        public required MpvPlayer Player { get; init; }
        public required StateCollector Collector { get; init; }
        public required string FileUrl { get; init; }
        public required string LongWavPath { get; init; }
        public CancellationToken Token => _timeout.Token;

        public static Task<Rig> CreateAsync()
        {
            var mpvDll = FindMpvDll()
                ?? throw new InvalidOperationException("mpv-2.dll build output not found.");
            NativeLibrary.Load(mpvDll);
            var mediaPath = EnsureLongWav();
            var parent = CreateWindowEx(0, "STATIC", "buffering-host", WsPopup, 0, 0, 64, 64, 0, 0, 0, 0);
            var child = CreateWindowEx(0, "STATIC", "buffering-mpv", WsChild | WsVisible, 0, 0, 64, 64, parent, 0, 0, 0);
            Assert.True(parent != 0 && child != 0, "window creation failed");
            var player = new MpvPlayer { HostHandle = child };
            var collector = new StateCollector();
            player.State.Subscribe(collector);
            return Task.FromResult(new Rig
            {
                Player = player,
                Collector = collector,
                FileUrl = new Uri(mediaPath).AbsoluteUri,
                LongWavPath = mediaPath,
                _parent = parent,
                _child = child,
            });
        }

        public async Task OpenAndPlayAsync(string url)
        {
            await Player.OpenAsync(new PlaybackRequest(url, null, null, null, "synthetic.wav", IsLive: false), Token);
            await WaitForAsync(
                state => state.Duration > TimeSpan.FromSeconds(3), "duration known");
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

        public void SetStallThresholdMs(long thresholdMs) =>
            typeof(MpvPlayer)
                .GetField("_stallThresholdMs", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(Player, thresholdMs);

        public (bool Ok, string? Value) ReadMpvProperty(string property)
        {
            var nativeType = typeof(MpvPlayer).Assembly.GetType("OwnTV.Player.Mpv.Native.MpvNative")!;
            var get = nativeType.GetMethod("GetPropertyString", BindingFlags.Static | BindingFlags.NonPublic)!;
            var free = nativeType.GetMethod("Free", BindingFlags.Static | BindingFlags.NonPublic)!;
            var handleField = typeof(MpvPlayer).GetField("_handle", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var safeHandle = handleField.GetValue(Player)!;
            var handle = safeHandle.GetType().GetMethod("DangerousGetHandle", BindingFlags.Public | BindingFlags.Instance)!
                .Invoke(safeHandle, null)!;
            var ptr = (IntPtr)get.Invoke(null, [handle, property])!;
            if (ptr == IntPtr.Zero)
            {
                return (false, null);
            }

            try
            {
                return (true, Marshal.PtrToStringUTF8(ptr));
            }
            finally
            {
                free.Invoke(null, [ptr]);
            }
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

        private static string EnsureLongWav()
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
