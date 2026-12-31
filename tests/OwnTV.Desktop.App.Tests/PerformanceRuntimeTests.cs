using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OwnTV.Application.Files;
using OwnTV.Application.Ports;
using OwnTV.Core.Domain;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Player.Mpv;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Phase 17.8 performance guards on synthetic data (Release-oriented, budgets are
/// deliberately generous so Debug runs stay deterministic while still catching
/// material regressions vs the 14.6 baselines). Exact timings are also appended to
/// %TEMP%\owntv-17-runtime\observations17-8.txt for the phase report. The 50k-channel
/// budget gate lives in MobileCatalogScaleTests (Storage.Tests) and is not duplicated.
/// </summary>
public sealed class PerformanceRuntimeTests
{
    [Fact]
    public async Task Catalog_Import5kScanAndSearchWithinBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();

        var importWatch = Stopwatch.StartNew();
        var result = await fx.Services.PlaylistImporter.ImportAllAsync(
            new PlaylistImportRequest("Big17", SourceUrl: "http://127.0.0.1/big.m3u",
                Content: new MemoryStream(Encoding.UTF8.GetBytes(BuildPlaylist(5_000)))), null, ct);
        importWatch.Stop();
        Assert.Equal(5_000, result.Channels.Channels);

        var scanWatch = Stopwatch.StartNew();
        var count = 0;
        await foreach (var _ in fx.Services.Channels.StreamAsync(
                           new ChannelFilter(result.Channels.SourceId, null, null, PageSize: 1000), ct))
        {
            count++;
        }

        scanWatch.Stop();
        Assert.Equal(5_000, count);

        var searchWatch = Stopwatch.StartNew();
        var hits = new List<Channel>();
        await foreach (var channel in fx.Services.Channels.StreamAsync(
                           new ChannelFilter(result.Channels.SourceId, null, "04999", PageSize: 100), ct))
        {
            hits.Add(channel);
        }

        searchWatch.Stop();
        Assert.Single(hits);

        Assert.True(importWatch.Elapsed < TimeSpan.FromSeconds(20), $"5k import took {importWatch.Elapsed}");
        Assert.True(scanWatch.Elapsed < TimeSpan.FromSeconds(3), $"5k scan took {scanWatch.Elapsed}");
        Assert.True(searchWatch.Elapsed < TimeSpan.FromSeconds(3), $"5k search took {searchWatch.Elapsed}");
        fx.Observe($"catalog5k import={importWatch.ElapsedMilliseconds}ms scan={scanWatch.ElapsedMilliseconds}ms search={searchWatch.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void FilesVisible_5kEntriesEachSortWithinBudget()
    {
        var random = new Random(17);
        var entries = new List<LocalFile>(5_000);
        for (var i = 0; i < 5_000; i++)
        {
            var kind = i % 10 == 0 ? LocalFileKind.Folder
                : i % 3 == 0 ? LocalFileKind.Video
                : i % 3 == 1 ? LocalFileKind.Audio
                : LocalFileKind.Subtitle; // sidecars exercise Visible filtering at scale
            entries.Add(new LocalFile(
                $"/synthetic/dir{i % 37}/file-{i:D5}.{ExtensionOf(kind)}",
                $"file-{i:D5}.{ExtensionOf(kind)}",
                kind,
                kind == LocalFileKind.Folder ? null : random.Next(1, 10_000_000),
                1_700_000_000_000L + random.Next(0, 100_000_000)));
        }

        var listing = new FileListing(entries);
        var timings = new List<string>();
        foreach (var sort in new[] { FileSort.Name, FileSort.Date, FileSort.Size, FileSort.Type })
        {
            foreach (var descending in new[] { false, true })
            {
                var watch = Stopwatch.StartNew();
                var visible = listing.Visible(sort, descending);
                watch.Stop();
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1),
                    $"{sort} desc={descending} took {watch.Elapsed}");
                Assert.All(visible, e =>
                    Assert.True(e.Kind is not (LocalFileKind.Subtitle or LocalFileKind.AudioSidecar)));
                // Folders lead in both directions (Core visible() grouping).
                var firstNonFolder = Array.FindIndex(
                    visible.ToArray(), e => e.Kind != LocalFileKind.Folder);
                if (firstNonFolder >= 0)
                {
                    Assert.All(visible.Take(firstNonFolder),
                        e => Assert.Equal(LocalFileKind.Folder, e.Kind));
                }

                timings.Add($"{sort}/{(descending ? "desc" : "asc")}={watch.ElapsedMilliseconds}ms");
            }
        }

        Fixture.ObserveStatic($"filesVisible5k [{string.Join(", ", timings)}]");
    }

    [Fact]
    public async Task ProfileSwitch_SettleWithinBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        await fx.Services.PlaylistImporter.ImportAllAsync(
            new PlaylistImportRequest("Prof17", SourceUrl: "http://127.0.0.1/prof.m3u",
                Content: new MemoryStream(Encoding.UTF8.GetBytes(BuildPlaylist(200)))), null, ct);

        var services = fx.Services;
        var profileA = services.CurrentProfile?.Id ?? 1;
        var profileB = (await services.Profiles.CreateAsync("Second17Perf", isKids: false, null, ct)).Id;

        var samples = new List<long>();
        for (var i = 0; i < 6; i++)
        {
            var target = i % 2 == 0 ? profileB : profileA;
            var watch = Stopwatch.StartNew();
            Assert.True(await services.Profiles.SwitchAsync(target, null, ct));
            await fx.WaitForProfileSettledAsync(target, ct);
            watch.Stop();
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3),
                $"switch #{i} to profile {target} settled in {watch.Elapsed}");
            samples.Add(watch.ElapsedMilliseconds);
        }

        samples.Sort();
        fx.Observe($"profileSwitch settle ms: [{string.Join(", ", samples)}] median={samples[samples.Count / 2]}ms max={samples[^1]}ms");
    }

    [Fact]
    public async Task ServersList_LoadDozensWithinBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        var profileA = fx.Services.CurrentProfile?.Id ?? 1;
        var vault = new FakeCredentialStore();
        var service = new RemoteServerConfigService(
            new MobileRemoteServerConfigStore(fx.Services.MobileDatabase), vault);

        var webDavIds = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            var dav = await service.CreateWebDavAsync(
                profileA, WebDavSource.Parse($"http://127.0.0.1:9/media{i}", "alice"),
                new WebDavCredentials("alice", $"dav-secret-{i}"), ct);
            webDavIds.Add(dav.Id);
            await service.CreateSmbAsync(
                profileA, SmbSource.Parse($"smb://nas-{i}/share{i}"),
                new SmbCredentials("alice", $"smb-secret-{i}"), ct);
            await service.CreateJellyfinAsync(
                profileA, $"http://127.0.0.1:9{i}", $"user-{i}", "alice", $"device-{i}", $"token-{i}", ct);
        }

        var watch = Stopwatch.StartNew();
        var list = await service.ListAsync(profileA, ct: ct);
        Assert.Equal(60, list.Count);
        foreach (var id in webDavIds)
        {
            var resolved = await service.ResolveWebDavCredentialsAsync(profileA, id, ct);
            Assert.Equal("alice", resolved.Username);
        }

        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"60-config list+resolve took {watch.Elapsed}");
        fx.Observe($"servers60 list+20resolves={watch.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task PlayerOpen_FirstPositionWithinBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        await using var rig = await PlayerRig.CreateAsync();

        var watch = Stopwatch.StartNew();
        await rig.Player.OpenAsync(new PlaybackRequest(
            $"{fx.Media.BaseUrl}/movie.wav", "OwnTV17Test/1.0", null, null, "Perf",
            IsLive: false), rig.Token);
        var first = await rig.WaitForAsync(
            s => s.Position > TimeSpan.Zero && s.Error is null,
            "first playing position", TimeSpan.FromSeconds(20));
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"first position took {watch.Elapsed}");
        _ = first;
        fx.Observe($"playerOpen->firstPosition={watch.ElapsedMilliseconds}ms (loopback wav)");
    }

    private static string ExtensionOf(LocalFileKind kind) => kind switch
    {
        LocalFileKind.Folder => "dir",
        LocalFileKind.Video => "mkv",
        LocalFileKind.Audio => "wav",
        _ => "srt",
    };

    private static string BuildPlaylist(int count)
    {
        var builder = new StringBuilder("#EXTM3U\n");
        for (var i = 0; i < count; i++)
        {
            builder.Append($"#EXTINF:-1 tvg-id=\"canal-{i:D5}\" group-title=\"G{i % 50}\",Canal {i:D5}\nhttp://127.0.0.1/{i}.wav\n");
        }

        return builder.ToString();
    }

    // --- fakes / servers / fixture (17.1-17.7 patterns) --------------------------------------------------------------------------------

    private sealed class FakeCredentialStore : ICredentialStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public Task SetAsync(string target, string? userName, string secret, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _values[target] = secret;
            return Task.CompletedTask;
        }

        public Task<string?> GetAsync(string target, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<string?>(_values.TryGetValue(target, out var secret) ? secret : null);
        }

        public Task DeleteAsync(string target, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _values.Remove(target);
            return Task.CompletedTask;
        }
    }

    private sealed class LoopbackMediaServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly byte[] _wav;

        public string BaseUrl { get; }

        private LoopbackMediaServer(TcpListener listener, byte[] wav)
        {
            _listener = listener;
            _wav = wav;
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        }

        public static LoopbackMediaServer Start(byte[] wav)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var server = new LoopbackMediaServer(listener, wav);
            _ = Task.Run(server.AcceptAsync);
            return server;
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (client)
                            {
                                var stream = client.GetStream();
                                var buffer = new byte[8192];
                                var read = 0;
                                while (read < buffer.Length)
                                {
                                    var n = await stream.ReadAsync(buffer.AsMemory(read), _stop.Token).ConfigureAwait(false);
                                    if (n == 0)
                                    {
                                        break;
                                    }

                                    read += n;
                                    if (Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
                                    {
                                        break;
                                    }
                                }

                                var head = Encoding.ASCII.GetBytes(
                                    $"HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nContent-Length: {_wav.Length}\r\nConnection: close\r\n\r\n");
                                await stream.WriteAsync(head, _stop.Token).ConfigureAwait(false);
                                await stream.WriteAsync(_wav, _stop.Token).ConfigureAwait(false);
                                await stream.FlushAsync(_stop.Token).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
                    });
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            _stop.Dispose();
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _dir;

        public required AppServices Services { get; init; }
        public required LoopbackMediaServer Media { get; init; }

        private Fixture(string dir)
        {
            _dir = dir;
        }

        public static async Task<Fixture> CreateAsync()
        {
            var dir = Path.Combine(Path.GetTempPath(), "owntv-17-perf", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var media = LoopbackMediaServer.Start(LoadWavBytes());
            var services = await AppServices.CreateAsync(
                Path.Combine(dir, "owntv-core.db"), TestContext.Current.CancellationToken);
            return new Fixture(dir) { Services = services, Media = media };
        }

        public async Task WaitForProfileSettledAsync(long profileId, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (Services.VodLibrary.ProfileId == profileId && Services.CurrentProfile?.Id == profileId)
                {
                    return;
                }

                await Task.Delay(10, ct);
            }

            throw new TimeoutException($"Profile {profileId} did not settle.");
        }

        private static byte[] LoadWavBytes()
        {
            var existing = Path.Combine(Path.GetTempPath(), "owntv-17-runtime", "media", "movie.wav");
            if (File.Exists(existing))
            {
                return File.ReadAllBytes(existing);
            }

            var dir = Path.Combine(Path.GetTempPath(), "owntv-17-perf-media");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "movie.wav");
            if (!File.Exists(path))
            {
                const int sampleRate = 8000;
                var samples = sampleRate * 12;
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

            return File.ReadAllBytes(path);
        }

        public void Observe(string detail) => ObserveStatic(detail);

        public static void ObserveStatic(string detail)
        {
            try
            {
                var dir = Path.Combine(Path.GetTempPath(), "owntv-17-runtime");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "observations17-8.txt"),
                    $"{DateTimeOffset.UtcNow:o} {detail}\n");
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            await Media.DisposeAsync();
            await Services.DisposeAsync();
            try { Directory.Delete(_dir, recursive: true); } catch { }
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

    private sealed class Collector : IObserver<PlaybackState>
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

    private sealed class PlayerRig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(120));
        private nint _parent;
        private nint _child;

        public required MpvPlayer Player { get; init; }
        public required Collector Collector { get; init; }
        public CancellationToken Token => _timeout.Token;

        public static Task<PlayerRig> CreateAsync()
        {
            var player = new MpvPlayer();
            var parent = CreateWindowEx(0, "STATIC", "perf17-host", WsPopup, 0, 0, 64, 64, 0, 0, 0, 0);
            var child = CreateWindowEx(0, "STATIC", "perf17-mpv", WsChild | WsVisible, 0, 0, 64, 64, parent, 0, 0, 0);
            Assert.True(parent != 0 && child != 0, "window creation failed");
            player.HostHandle = child;
            var collector = new Collector();
            player.State.Subscribe(collector);
            return Task.FromResult(new PlayerRig
            {
                Player = player,
                Collector = collector,
                _parent = parent,
                _child = child,
            });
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

                await Task.Delay(25, Token);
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
    }
}
