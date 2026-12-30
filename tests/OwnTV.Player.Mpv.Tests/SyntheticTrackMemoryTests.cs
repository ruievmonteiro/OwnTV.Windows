using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using OwnTV.Application.Ports;

namespace OwnTV.Player.Mpv.Tests;

/// <summary>
/// Track-list identity + remembered-choice apply on the real libmpv build (Phase 16.3):
/// rich descriptors (lang/codec/selected) from <c>track-list</c>, same-basename subtitle
/// sidecar autoload (the 14.3 seam), a stored "off" turning the autoloaded sub off, and a
/// missing preferred audio language leaving playback untouched. Synthetic media only.
/// </summary>
public sealed class SyntheticTrackMemoryTests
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
    public async Task TrackList_ExposesRichDescriptors_AndSidecarAutoloadsByBasename()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.OpenAsync(new PlaybackRequest(rig.MediaUrl, null, null, null, "movie.wav", IsLive: false));
        await rig.WaitForAsync(state => state.Position >= TimeSpan.FromSeconds(0.3), "playing");

        var audio = await rig.Player.GetAudioTracksAsync(rig.Token);
        Assert.Single(audio);
        Assert.Contains("pcm", audio[0].Codec ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.True(audio[0].Selected);

        var subs = await rig.Player.GetSubtitleTracksAsync(rig.Token);
        // The WAV embeds no subtitles: any subtitle track is the autoloaded same-name sidecar.
        Assert.NotEmpty(subs);
        Assert.Contains(subs, s => (s.Codec ?? string.Empty).Contains("subrip", StringComparison.OrdinalIgnoreCase)
            || (s.Codec ?? string.Empty).Contains("srt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RememberedOff_TurnsAutoloadedSubtitleOff_MissingAudioLangLeavesPlayback()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.OpenAsync(new PlaybackRequest(
            rig.MediaUrl, null, null, null, "movie.wav", IsLive: false,
            PreferredAudioLang: "deu",               // no German track exists -> no change
            PreferredSubtitleLang: "off"));          // stored disabled -> sid off
        await rig.WaitForAsync(state => state.Position >= TimeSpan.FromSeconds(0.3), "playing");

        var audio = await rig.Player.GetAudioTracksAsync(rig.Token);
        Assert.Single(audio);
        Assert.True(audio[0].Selected);

        var subs = await rig.Player.GetSubtitleTracksAsync(rig.Token);
        Assert.NotEmpty(subs);
        Assert.All(subs, s => Assert.False(s.Selected));
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(90));
        private nint _parent;
        private nint _child;

        public required MpvPlayer Player { get; init; }
        public required StateCollector Collector { get; init; }
        public required string MediaUrl { get; init; }
        public CancellationToken Token => _timeout.Token;

        public static Task<Rig> CreateAsync()
        {
            var mpvDll = FindMpvDll()
                ?? throw new InvalidOperationException("mpv-2.dll build output not found.");
            NativeLibrary.Load(mpvDll);
            var mediaPath = EnsureMovieWithSidecar();
            var parent = CreateWindowEx(0, "STATIC", "tracks-host", WsPopup, 0, 0, 64, 64, 0, 0, 0, 0);
            var child = CreateWindowEx(0, "STATIC", "tracks-mpv", WsChild | WsVisible, 0, 0, 64, 64, parent, 0, 0, 0);
            Assert.True(parent != 0 && child != 0, "window creation failed");
            var player = new MpvPlayer { HostHandle = child };
            var collector = new StateCollector();
            player.State.Subscribe(collector);
            return Task.FromResult(new Rig
            {
                Player = player,
                Collector = collector,
                MediaUrl = new Uri(mediaPath).AbsoluteUri,
                _parent = parent,
                _child = child,
            });
        }

        public async Task OpenAsync(PlaybackRequest request)
        {
            await Player.OpenAsync(request, Token);
            await WaitForAsync(state => state.Duration > TimeSpan.FromSeconds(3), "duration known");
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

        private static string EnsureMovieWithSidecar()
        {
            var dir = Path.Combine(Path.GetTempPath(), "owntv-tracks163");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "movie.wav");
            var srtPath = Path.Combine(dir, "movie.srt");
            if (!File.Exists(srtPath))
            {
                File.WriteAllText(srtPath,
                    "1\r\n00:00:00,500 --> 00:00:02,000\r\nHello from the sidecar\r\n\r\n" +
                    "2\r\n00:00:03,000 --> 00:00:05,000\r\nSecond cue\r\n\r\n",
                    Encoding.UTF8);
            }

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
