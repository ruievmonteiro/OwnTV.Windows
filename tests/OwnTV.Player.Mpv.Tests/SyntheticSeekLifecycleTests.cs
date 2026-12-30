using System.Runtime.InteropServices;
using System.Text;
using OwnTV.Application.Ports;

namespace OwnTV.Player.Mpv.Tests;

/// <summary>
/// Seek/lifecycle characterization on the real libmpv build (Phase 16.4 audit §8/§9):
/// seek while paused stays paused, seek beyond duration settles at the end without
/// hanging, and a Stop racing an Open always wins (no load starts after the stop).
/// Synthetic WAV only.
/// </summary>
public sealed class SyntheticSeekLifecycleTests
{
    private sealed class DiagCapture : IPlaybackDiagnostics
    {
        private readonly List<string> _events = [];

        public void Event(string name, string? detail = null)
        {
            lock (_events) { _events.Add(detail is null ? name : $"{name} {detail}"); }
        }

        public void Error(string name, Exception exception)
        {
            lock (_events) { _events.Add($"ERROR {name}: {exception.GetType().Name} {exception.Message}"); }
        }

        public string Tail()
        {
            lock (_events) { return string.Join(" | ", _events.TakeLast(40)); }
        }
    }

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
    public async Task SeekWhilePaused_StaysPausedAndPositionMoves()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.OpenAsync(rig.MediaUrl);
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(0.3), "playing");

        await rig.Player.SetPausedAsync(true, rig.Token);
        await rig.WaitForAsync(s => s.IsPaused, "paused");

        await rig.Player.SeekToAsync(5, rig.Token);
        var sought = await rig.WaitForAsync(
            s => s.Position >= TimeSpan.FromSeconds(4.5), "position after seek while paused",
            TimeSpan.FromSeconds(10));
        Assert.True(sought.IsPaused, "seek while paused must not resume playback");

        await Task.Delay(800, rig.Token);
        var settled = rig.Collector.Latest!;
        Assert.True(settled.IsPaused);
        Assert.True(settled.Position < TimeSpan.FromSeconds(6),
            $"paused position must not advance, was {settled.Position}");

        await rig.Player.SetPausedAsync(false, rig.Token);
        await rig.WaitForAsync(s => !s.IsPaused && s.Position > sought.Position, "resumed after seek");
    }

    [Fact]
    public async Task SeekBeyondDuration_SettlesAtEndWithoutHanging()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.OpenAsync(rig.MediaUrl);
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(0.3), "playing");

        await rig.Player.SeekToAsync(9999, rig.Token);
        var ended = await rig.WaitForAsync(
            s => s.EndReached || s.Error is not null
                || (s.Duration > TimeSpan.Zero && s.Position >= s.Duration - TimeSpan.FromSeconds(0.5)),
            "end settled after overshoot seek", TimeSpan.FromSeconds(15));
        Assert.True(ended.EndReached || ended.Error is not null,
            $"overshoot seek should settle as end/error, was: {ended}");

        await Task.Delay(500, rig.Token);
        Assert.False(rig.Collector.Latest!.IsPlaying);
    }

    [Fact]
    public async Task OpenRacedWithStop_StopAlwaysWins()
    {
        await using var rig = await Rig.CreateAsync();
        for (var i = 0; i < 6; i++)
        {
            var openTask = rig.Player.OpenAsync(
                new PlaybackRequest(rig.MediaUrl, null, null, null, "synthetic.wav", IsLive: false),
                rig.Token);
            await rig.Player.StopAsync(rig.Token);
            try
            {
                await openTask;
            }
            catch (OperationCanceledException)
            {
                // A cancelled open is an acceptable stop outcome.
            }

            await rig.WaitForAsync(s => !s.IsPlaying, $"iteration {i}: not playing after stop",
                TimeSpan.FromSeconds(10));
            Assert.True(rig.Collector.Latest!.Position < TimeSpan.FromSeconds(1),
                $"iteration {i}: playback started after stop (position {rig.Collector.Latest.Position})");
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(120));
        private nint _parent;
        private nint _child;

        public required MpvPlayer Player { get; init; }
        public required StateCollector Collector { get; init; }
        public required DiagCapture Diag { get; init; }
        public required string MediaUrl { get; init; }
        public CancellationToken Token => _timeout.Token;

        public static Task<Rig> CreateAsync()
        {
            var mpvDll = FindMpvDll()
                ?? throw new InvalidOperationException("mpv-2.dll build output not found.");
            NativeLibrary.Load(mpvDll);
            var mediaPath = EnsureLongWav();
            var parent = CreateWindowEx(0, "STATIC", "seek-host", WsPopup, 0, 0, 64, 64, 0, 0, 0, 0);
            var child = CreateWindowEx(0, "STATIC", "seek-mpv", WsChild | WsVisible, 0, 0, 64, 64, parent, 0, 0, 0);
            Assert.True(parent != 0 && child != 0, "window creation failed");
            var diag = new DiagCapture();
            var player = new MpvPlayer(diag) { HostHandle = child };
            var collector = new StateCollector();
            player.State.Subscribe(collector);
            return Task.FromResult(new Rig
            {
                Player = player,
                Collector = collector,
                Diag = diag,
                MediaUrl = new Uri(mediaPath).AbsoluteUri,
                _parent = parent,
                _child = child,
            });
        }

        public async Task OpenAsync(string url)
        {
            await Player.OpenAsync(
                new PlaybackRequest(url, null, null, null, "synthetic.wav", IsLive: false), Token);
            await WaitForAsync(s => s.Duration > TimeSpan.FromSeconds(3), "duration known");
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
                $"Timed out waiting for {what}. Last state: {(Collector.Latest?.ToString() ?? "<none>")} Diag: {Diag.Tail()}");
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
