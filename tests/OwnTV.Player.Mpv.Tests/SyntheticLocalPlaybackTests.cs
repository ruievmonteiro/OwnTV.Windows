using System.Runtime.InteropServices;
using OwnTV.Application.Ports;
using OwnTV.Player.Mpv;

namespace OwnTV.Player.Mpv.Tests;

/// <summary>
/// Fase 6.1: exercises the real libmpv engine against a locally generated synthetic
/// WAV (4s sine, no network/streams/credentials) in an isolated temp directory.
/// Skips when no mpv-2.dll build output is present next to the app build.
/// </summary>
public sealed class SyntheticLocalPlaybackTests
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
        uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hwnd);

    private const uint WsPopup = 0x80000000;
    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;

    [Fact]
    public async Task SyntheticWav_PlaysPausesSeeksChangesSpeedAndDisposesCleanly()
    {
        var mpvDll = FindMpvDll();
        if (mpvDll is null)
        {
            Assert.Skip("mpv-2.dll build output not found (expected next to the Desktop.App build).");
            return;
        }

        NativeLibrary.Load(mpvDll);
        var mediaPath = EnsureSyntheticWav();
        Assert.True(File.Exists(mediaPath), $"Synthetic media missing: {mediaPath}");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var collector = new StateCollector();
        MpvPlayer? player = null;
        nint parent = 0, child = 0;
        try
        {
            parent = CreateWindowEx(0, "STATIC", "fase6-host", WsPopup, 0, 0, 64, 64, 0, 0, 0, 0);
            Assert.True(parent != 0, "Failed to create hidden parent window.");
            child = CreateWindowEx(0, "STATIC", "fase6-mpv", WsChild | WsVisible, 0, 0, 64, 64, parent, 0, 0, 0);
            Assert.True(child != 0, "Failed to create hidden child window for mpv wid.");

            player = new MpvPlayer { HostHandle = child };
            player.State.Subscribe(collector);

            await player.OpenAsync(new PlaybackRequest(
                new Uri(mediaPath).AbsoluteUri, null, null, null, "synthetic.wav", IsLive: false), timeout.Token);

            var playing = await WaitForAsync(collector,
                s => s.IsPlaying && s.Duration > TimeSpan.FromSeconds(3) && s.Duration < TimeSpan.FromSeconds(5),
                "playing with ~4s duration");
            Assert.Null(playing.Error);

            var audioTracks = await player.GetAudioTracksAsync(timeout.Token);
            Assert.True(audioTracks.Count >= 1, $"Expected >=1 audio track, got {audioTracks.Count}.");
            var subtitleTracks = await player.GetSubtitleTracksAsync(timeout.Token);
            Assert.Empty(subtitleTracks);

            await player.SetPausedAsync(true, timeout.Token);
            await WaitForAsync(collector, s => s.IsPaused, "paused state");

            await player.SetPausedAsync(false, timeout.Token);
            await WaitForAsync(collector, s => s.IsPlaying && !s.IsPaused, "resumed playing");

            await player.SeekAsync(1, timeout.Token);
            await WaitForAsync(collector, s => s.Position >= TimeSpan.FromSeconds(1.2), "position after +1s seek",
                TimeSpan.FromSeconds(10));

            await player.SetSpeedAsync(2.0, timeout.Token);
            await WaitForAsync(collector, s => Math.Abs(s.Speed - 2.0) < 0.01, "speed 2x state",
                TimeSpan.FromSeconds(10));
        }
        finally
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            player?.Dispose();
            stopwatch.Stop();
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15),
                $"Dispose took too long: {stopwatch.Elapsed}.");
            if (child != 0) { DestroyWindow(child); }
            if (parent != 0) { DestroyWindow(parent); }
        }
    }

    /// <summary>
    /// Seek policy seam: live-edge playback is not seekable, a catch-up archive (still flagged
    /// live for buffering) is, and VOD always is.
    /// </summary>
    [Theory]
    [InlineData(true, false, false)]  // live edge: no seek
    [InlineData(true, true, true)]    // catch-up archive: seekable
    [InlineData(false, false, true)]  // VOD: seekable
    [InlineData(false, true, true)]   // archive flag without live: seekable
    public void SeekAllowedFollowsLiveEdgeVersusArchive(bool isLive, bool isArchive, bool expected)
    {
        Assert.Equal(expected, MpvPlayer.SeekAllowed(isLive, isArchive));
    }

    /// <summary>
    /// Regression for the catch-up seek block: with <c>IsLive: true</c>, seeks no-op at the live
    /// edge but work when the same load is flagged as a catch-up archive; VOD seeking is covered
    /// by <see cref="SyntheticWav_PlaysPausesSeeksChangesSpeedAndDisposesCleanly"/>.
    /// </summary>
    [Fact]
    public async Task SeekGuard_LiveEdgeNoOpsCatchupArchiveSeeks()
    {
        var mpvDll = FindMpvDll();
        if (mpvDll is null)
        {
            Assert.Skip("mpv-2.dll build output not found (expected next to the Desktop.App build).");
            return;
        }

        NativeLibrary.Load(mpvDll);
        var mediaPath = EnsureSyntheticWav();
        Assert.True(File.Exists(mediaPath), $"Synthetic media missing: {mediaPath}");
        var url = new Uri(mediaPath).AbsoluteUri;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var collector = new StateCollector();
        MpvPlayer? player = null;
        nint parent = 0, child = 0;
        try
        {
            parent = CreateWindowEx(0, "STATIC", "fase6-host", WsPopup, 0, 0, 64, 64, 0, 0, 0, 0);
            Assert.True(parent != 0, "Failed to create hidden parent window.");
            child = CreateWindowEx(0, "STATIC", "fase6-mpv", WsChild | WsVisible, 0, 0, 64, 64, parent, 0, 0, 0);
            Assert.True(child != 0, "Failed to create hidden child window for mpv wid.");

            player = new MpvPlayer { HostHandle = child };
            player.State.Subscribe(collector);

            // Live edge: absolute and relative seeks are no-ops while paused near the start.
            await player.OpenAsync(new PlaybackRequest(
                url, null, null, null, "synthetic.wav", IsLive: true, IsArchive: false), timeout.Token);
            await WaitForAsync(collector,
                s => s.Duration > TimeSpan.FromSeconds(3) && s.Duration < TimeSpan.FromSeconds(5),
                "live-edge load with ~4s duration");
            await player.SetPausedAsync(true, timeout.Token);
            await WaitForAsync(collector, s => s.IsPaused, "paused at live edge");

            await player.SeekToAsync(3, timeout.Token);
            await player.SeekAsync(1, timeout.Token);
            await Task.Delay(600, timeout.Token);
            Assert.True(collector.Latest!.Position < TimeSpan.FromSeconds(1.5),
                $"Live-edge seek must be a no-op, position was {collector.Latest.Position}.");

            // Same live flag, catch-up archive: both seek forms work again.
            await player.OpenAsync(new PlaybackRequest(
                url, null, null, null, "synthetic.wav", IsLive: true, IsArchive: true), timeout.Token);
            await WaitForAsync(collector,
                s => s.Duration > TimeSpan.FromSeconds(3) && s.Duration < TimeSpan.FromSeconds(5),
                "archive load with ~4s duration");
            await player.SetPausedAsync(true, timeout.Token);
            await WaitForAsync(collector, s => s.IsPaused, "paused in archive");

            await player.SeekToAsync(2, timeout.Token);
            await WaitForAsync(collector, s => s.Position >= TimeSpan.FromSeconds(1.8),
                "archive absolute seek to 2s", TimeSpan.FromSeconds(10));

            await player.SeekAsync(-1, timeout.Token);
            await WaitForAsync(collector,
                s => s.Position >= TimeSpan.FromSeconds(0.8) && s.Position <= TimeSpan.FromSeconds(1.5),
                "archive relative seek back by 1s", TimeSpan.FromSeconds(10));
        }
        finally
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            player?.Dispose();
            stopwatch.Stop();
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15),
                $"Dispose took too long: {stopwatch.Elapsed}.");
            if (child != 0) { DestroyWindow(child); }
            if (parent != 0) { DestroyWindow(parent); }
        }
    }

    private static async Task<PlaybackState> WaitForAsync(StateCollector collector,
        Func<PlaybackState, bool> predicate, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (DateTime.UtcNow < deadline)
        {
            var latest = collector.Latest;
            if (latest is not null && predicate(latest))
            {
                return latest;
            }

            await Task.Delay(100);
        }

        var last = collector.Latest;
        throw new TimeoutException(
            $"Timed out waiting for {what}. Last state: {(last is null ? "<none>" : last.ToString())}");
    }

    private static string? FindMpvDll()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OwnTV.Windows.sln")))
        {
            dir = dir.Parent;
        }

        if (dir is null) { return null; }
        string[] candidates =
        [
            "src/OwnTV.Desktop.App/bin/Debug/net10.0-windows/mpv-2.dll",
            "src/OwnTV.Desktop.App/bin/Release/net10.0-windows/mpv-2.dll",
            "src/OwnTV.Desktop.App/bin/Debug/net10.0-windows/win-x64/mpv-2.dll",
            "src/OwnTV.Desktop.App/bin/Release/net10.0-windows/win-x64/mpv-2.dll",
        ];
        return candidates.Select(c => Path.Combine(dir.FullName, c)).FirstOrDefault(File.Exists);
    }

    private static string EnsureSyntheticWav()
    {
        var dir = Path.Combine(Path.GetTempPath(), "owntv-fase6");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "synthetic.wav");
        if (File.Exists(path)) { return path; }

        const int sampleRate = 8000;
        const int seconds = 4;
        var samples = sampleRate * seconds;
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        var dataBytes = samples * 2;
        writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);
        for (var i = 0; i < samples; i++)
        {
            writer.Write((short)(12000 * Math.Sin(2 * Math.PI * 440 * i / sampleRate)));
        }

        return path;
    }
}
