using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using OwnTV.Application.Ports;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Player.Mpv;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Phase 17.2 runtime validation: a synthetic catalog seeded through the real M3U importer
/// into an isolated temp DB (AppServices.CreateAsync(databasePath) seam), guide fetched
/// over loopback HTTP in plain/gzip/XZ forms and asserted as stored rows through the real
/// programme/guide queries, and live playback of a seeded channel over loopback HTTP with
/// headers/UA observed at the server. No real DB, streams or credentials.
/// </summary>
public sealed class LiveEpgRuntimeTests
{
    private static readonly DateTimeOffset WindowFrom = new(2026, 12, 30, 10, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset WindowTo = new(2026, 12, 30, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset NoonUtc = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private const string GuideXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><tv>" +
        "<channel id=\"canal1\"><display-name>Canal One</display-name></channel>" +
        "<programme channel=\"canal1\" start=\"20261230110000 +0000\" stop=\"20261230120000 +0000\">" +
        "<title>News</title><desc>Report desc</desc></programme>" +
        "<programme channel=\"canal1\" start=\"20261230070000 -0500\" stop=\"20261230090000 -0500\">" +
        "<title>Movie</title></programme>" +
        "<programme channel=\"canal2\" start=\"20261230173000 +0530\" stop=\"20261230190000 +0530\">" +
        "<title>Show</title><desc>Regional show</desc></programme>" +
        "</tv>";

    // XZ payload (preset 6) of GuideXml above, generated with Python lzma (13.4b approach).
    private const string GuideXmlXzBase64 =
        "/Td6WFoAAATm1rRGAgAhARYAAAB0L+Wj4AICAONdAB4Py4cR2M5mkQ+DHsr9ezPUf+m32igxdiVm" +
        "IE0qCW1q9ylwODDnzCpzdkgjc2sM/LKBL9Ma637738S4A96+EuRIkKuudo303WojzFsV4TJ/qrhV" +
        "Pi54R4yLQSzIG/R6oadDtFUIwvF42yC6HXJ7XgL1fokHx8qy7i+AS9zrvLgyf+m6qTYglDBLVuo+" +
        "qFDwojNUYX0n+rw8YJIm5mKDcU5OcNzK837XUwL3c6/5EQimqM1PVI1+puJdnIrDChsKrWRRWsyK" +
        "/Vg47dVKuzC93cCzkDNMgdp46M8toLjjNrGeTrMEAAB8Pfya0B2VJAAB/wGDBAAAqOcU4rHEZ/sC" +
        "AAAAAARZWg==";

    [Fact]
    public async Task SeededCatalog_ImportCategoriesFavorites_AndEpgFormsCompose()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();

        // --- import (timed) ------------------------------------------------------------------
        var importWatch = Stopwatch.StartNew();
        var result = await fx.Services.PlaylistImporter.ImportAllAsync(
            new PlaylistImportRequest("Synthetic17", SourceUrl: "http://127.0.0.1/guide.m3u",
                Content: new MemoryStream(Encoding.UTF8.GetBytes(fx.Playlist()))), null, ct);
        importWatch.Stop();
        Assert.Equal(6, result.Channels.Channels);
        Assert.True(importWatch.Elapsed < TimeSpan.FromSeconds(15), $"import took {importWatch.Elapsed}");
        fx.Observe($"import 6 channels in {importWatch.ElapsedMilliseconds}ms; categories={result.Channels.Categories}");

        var sourceId = result.Channels.SourceId;

        // --- categories + no-category fallback ----------------------------------------------
        var categories = await fx.Services.Categories.ListAsync(sourceId, ct);
        Assert.Contains(categories, c => c.Name == "News");
        Assert.Contains(categories, c => c.Name == "Docs");

        var all = new List<Channel>();
        await foreach (var channel in fx.Services.Channels.StreamAsync(
                           new ChannelFilter(sourceId, null, null, PageSize: 100), ct))
        {
            all.Add(channel);
        }

        Assert.Equal(6, all.Count);
        // The channel without group-title is reachable in the unfiltered (All) listing.
        Assert.Contains(all, c => c.Name == "No Category Channel");
        Assert.Contains(all, c => c.Name.Contains("No Epg", StringComparison.Ordinal));

        var newsCategory = categories.First(c => c.Name == "News");
        var newsChannels = new List<Channel>();
        await foreach (var channel in fx.Services.Channels.StreamAsync(
                           new ChannelFilter(sourceId, newsCategory.Id, null, PageSize: 100), ct))
        {
            newsChannels.Add(channel);
        }

        Assert.Equal(2, newsChannels.Count);

        // EPG keys (guide correspondence incl. quality-tagged ids) ---------------------------
        var epgKeys = await fx.Services.Channels.ListEpgKeysAsync(sourceId, ct);
        Assert.Contains("canal1", epgKeys);
        Assert.Contains("canal1@fhd", epgKeys);
        Assert.Contains("canal2@schweiz", epgKeys);

        var guideChannels = await fx.Services.Channels.ListGuideChannelsAsync(null, null, ct);
        Assert.Equal(5, guideChannels.Count); // the tvg-id-less channel has no guide identity
        Assert.Contains(guideChannels, g => g.EpgKey == "canal1@fhd");

        // --- favorites: toggle, list, profile isolation -------------------------------------
        var profileId = fx.Services.CurrentProfile?.Id ?? 1;
        var canalOne = all.First(c => c.Name == "Canal One");
        var favoriteKey = $"{canalOne.Id.SourceId}:{canalOne.Id.NativeId}";
        await fx.Services.ChannelFavorites.SetAsync(profileId, favoriteKey, canalOne.Name, true, ct);
        var favorites = await fx.Services.ChannelFavorites.ListAsync(profileId, ct);
        Assert.Contains(favorites, f => f.Key == favoriteKey);

        var secondProfile = await fx.Services.Profiles.CreateAsync("Second17", isKids: false, null, ct);
        var otherFavorites = await fx.Services.ChannelFavorites.ListAsync(secondProfile.Id, ct);
        Assert.DoesNotContain(otherFavorites, f => f.Key == favoriteKey);

        // Toggle off is honoured by the same per-profile list.
        await fx.Services.ChannelFavorites.SetAsync(profileId, favoriteKey, canalOne.Name, false, ct);
        var afterToggleOff = await fx.Services.ChannelFavorites.ListAsync(profileId, ct);
        Assert.DoesNotContain(afterToggleOff, f => f.Key == favoriteKey);
        fx.Observe("favorites toggle on/off + per-profile isolation observed");

        // --- EPG fetch+apply in plain, gzip, XZ forms over loopback -------------------------
        var guideWatch = Stopwatch.StartNew();
        foreach (var form in new[] { "xml", "gz", "xz" })
        {
            var batch = await fx.Services.XmltvEpg.FetchAsync(
                sourceId, $"{fx.GuideServer.BaseUrl}/guide.{form}", null, ct);
            var applied = await fx.Services.EpgStore.ApplyAsync(sourceId, batch, ct);
            Assert.True(applied >= 3, $"form {form}: expected >=3 stored programmes, got {applied}");
        }

        guideWatch.Stop();
        fx.Observe($"guide plain+gzip+XZ fetch/apply in {guideWatch.ElapsedMilliseconds}ms");

        // --- stored rows through the real programme query ------------------------------------
        var window = new GuideWindow(
            ["canal1", "canal1@fhd", "canal2", "canal2@schweiz", "nocat"], WindowFrom, WindowTo);
        var programmes = await fx.Services.Programmes.ListAsync(window, ct);

        var canal1 = programmes.Where(p => p.ChannelKey == "canal1").OrderBy(p => p.StartUtc).ToArray();
        Assert.Equal(2, canal1.Length);
        Assert.Equal("News", canal1[0].Title);
        Assert.Equal("Report desc", canal1[0].Description);
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 11, 0, 0, TimeSpan.Zero), canal1[0].StartUtc);
        // -0500 offsets converted to the correct UTC instants; no <desc> stays null.
        Assert.Equal("Movie", canal1[1].Title);
        Assert.Null(canal1[1].Description);
        Assert.Equal(NoonUtc, canal1[1].StartUtc);
        Assert.Equal(NoonUtc.AddHours(2), canal1[1].EndUtc);

        // Quality fan-out: the .fhd variant received the base channel's programmes as rows.
        var fhd = programmes.Where(p => p.ChannelKey == "canal1@fhd").ToArray();
        Assert.Equal(2, fhd.Length);

        // +0530 programme converted to the same noon-UTC instant.
        var canal2 = programmes.Where(p => p.ChannelKey == "canal2").ToArray();
        Assert.Single(canal2);
        Assert.Equal(NoonUtc, canal2[0].StartUtc);

        // Regional tag is NOT filled from the base channel; no-guide channel stays empty.
        Assert.DoesNotContain(programmes, p => p.ChannelKey == "canal2@schweiz");
        Assert.DoesNotContain(programmes, p => p.ChannelKey == "nocat");

        // The EPG store stamp advanced after the loopback applies.
        Assert.NotNull(await fx.Services.EpgStore.LastUpdatedAsync(ct));

        // Now/next at 11:30Z (strictly before noon): News (11:00+0000) is current; the
        // -0500 programme only becomes current at its correct 12:00Z instant.
        var at1130 = await fx.Services.Programmes.ListAsync(
            new GuideWindow(["canal1"],
                new DateTimeOffset(2026, 12, 30, 11, 30, 0, TimeSpan.Zero), NoonUtc), ct);
        Assert.Contains(at1130, p => p.Title == "News");
        Assert.DoesNotContain(at1130, p => p.Title == "Movie");

        var at1230 = await fx.Services.Programmes.ListAsync(
            new GuideWindow(["canal1"], NoonUtc, NoonUtc.AddHours(1)), ct);
        Assert.Contains(at1230, p => p.Title == "Movie");
        Assert.DoesNotContain(at1230, p => p.Title == "News");

        fx.Observe($"stored rows: canal1={canal1.Length} fhd={fhd.Length} canal2={canal2.Length} schweiz=0");

        // --- stale batch is a no-op ----------------------------------------------------------
        var stale = await fx.Services.EpgStore.ApplyAsync(sourceId,
            new EpgBatch(
                [new Programme("canal1", WindowFrom, NoonUtc, "StaleTitle", null, null, sourceId)],
                DateTimeOffset.UtcNow.AddHours(-1)), ct);
        Assert.Equal(0, stale);
        var afterStale = await fx.Services.Programmes.ListAsync(
            new GuideWindow(["canal1"], WindowFrom, WindowTo), ct);
        Assert.DoesNotContain(afterStale, p => p.Title == "StaleTitle");

        // --- cancelled fetch applies nothing --------------------------------------------------
        using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fx.Services.XmltvEpg.FetchAsync(sourceId, $"{fx.GuideServer.BaseUrl}/slow.xml", null, cancelCts.Token));
        var afterCancel = await fx.Services.Programmes.ListAsync(window, ct);
        Assert.Equal(programmes.Count, afterCancel.Count);
    }

    [Fact]
    public async Task SeededChannel_PlaysOverLoopback_RapidSwitchKeepsNewest()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        var result = await fx.Services.PlaylistImporter.ImportAllAsync(
            new PlaylistImportRequest("Synthetic17", SourceUrl: "http://127.0.0.1/guide.m3u",
                Content: new MemoryStream(Encoding.UTF8.GetBytes(fx.Playlist()))), null, ct);
        Assert.Equal(6, result.Channels.Channels);

        var channels = new List<Channel>();
        await foreach (var channel in fx.Services.Channels.StreamAsync(
                           new ChannelFilter(result.Channels.SourceId, null, null, PageSize: 100), ct))
        {
            channels.Add(channel);
        }

        var canalOne = channels.First(c => c.Name == "Canal One");
        var canalTwo = channels.First(c => c.Name == "Canal Two");
        Assert.Contains("/one.wav", canalOne.StreamUrl, StringComparison.Ordinal);

        await using var rig = await PlayerRig.CreateAsync();
        await rig.Player.OpenAsync(new PlaybackRequest(
            canalOne.StreamUrl, "OwnTV17Test/1.0", null, null, canalOne.Name,
            IsLive: true, HttpHeaders: "X-Test: live17"), rig.Token);
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(0.2) && s.Error is null,
            "seeded channel playing over loopback", TimeSpan.FromSeconds(25));

        var firstRequests = fx.MediaServer.Requests.Where(r => r.Path.Contains("one.wav", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(firstRequests);
        Assert.Contains("OwnTV17Test/1.0", firstRequests[0].UserAgent, StringComparison.Ordinal);
        Assert.Equal("live17", firstRequests[0].TestHeader);
        fx.Observe($"live playback: UA+headers observed at loopback server (requests={fx.MediaServer.Requests.Count})");

        // Rapid switch: newest load wins, no error resurrects from the superseded one.
        await rig.Player.OpenAsync(new PlaybackRequest(
            canalTwo.StreamUrl, "OwnTV17Test/1.0", null, null, canalTwo.Name,
            IsLive: true, HttpHeaders: "X-Test: live17"), rig.Token);
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(0.2) && s.Error is null,
            "switched channel playing", TimeSpan.FromSeconds(25));
        await Task.Delay(800, rig.Token);
        Assert.Null(rig.Collector.Latest?.Error);
        Assert.Contains(fx.MediaServer.Requests, r => r.Path.Contains("two.wav", StringComparison.Ordinal));
        fx.Observe("rapid channel switch: newest playing, no resurfaced error");
    }

    // --- fixture --------------------------------------------------------------------------------

    private sealed record MediaRequest(string Path, string UserAgent, string? TestHeader);

    private sealed class LoopbackHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<MediaRequest> _requests = [];
        private readonly object _gate = new();
        private readonly byte[] _wav;
        private readonly IReadOnlyDictionary<string, byte[]>? _bodies;

        public string BaseUrl { get; }

        private LoopbackHttpServer(TcpListener listener, byte[] wav,
            IReadOnlyDictionary<string, byte[]>? bodies)
        {
            _listener = listener;
            _wav = wav;
            _bodies = bodies;
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        }

        public IReadOnlyList<MediaRequest> Requests
        {
            get { lock (_gate) { return _requests.ToArray(); } }
        }

        /// <summary>Media server: any path streams the same synthetic WAV.</summary>
        public static LoopbackHttpServer StartMedia(byte[] wav)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var server = new LoopbackHttpServer(listener, wav, bodies: null);
            _ = Task.Run(server.AcceptMediaAsync);
            return server;
        }

        /// <summary>Guide server: routes by path to prebuilt bodies; /slow.xml delays.</summary>
        public static LoopbackHttpServer StartGuide(IReadOnlyDictionary<string, byte[]> bodies)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var server = new LoopbackHttpServer(listener, [], bodies);
            _ = Task.Run(server.AcceptGuideAsync);
            return server;
        }

        private async Task AcceptMediaAsync()
        {
            await AcceptLoopAsync(async (path, stream, ct) =>
            {
                await WriteAsync(stream, 200, "OK", _wav, "audio/wav", ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        private async Task AcceptGuideAsync()
        {
            await AcceptLoopAsync(async (path, stream, ct) =>
            {
                if (path.Contains("slow", StringComparison.Ordinal))
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                }

                if (_bodies is not null && _bodies.TryGetValue(path, out var body))
                {
                    await WriteAsync(stream, 200, "OK", body, "application/xml", ct).ConfigureAwait(false);
                }
                else
                {
                    await WriteAsync(stream, 404, "Not Found", [], "text/plain", ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }

        private async Task AcceptLoopAsync(Func<string, NetworkStream, CancellationToken, Task> respond)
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
                                var head = await ReadHeadersAsync(stream, _stop.Token).ConfigureAwait(false);
                                var path = PathOf(head);
                                lock (_gate)
                                {
                                    _requests.Add(new MediaRequest(
                                        path,
                                        HeaderValue(head, "User-Agent") ?? string.Empty,
                                        HeaderValue(head, "X-Test")));
                                }

                                await respond(path, stream, _stop.Token).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
                    });
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }
        }

        private static async Task WriteAsync(NetworkStream stream, int status, string reason,
            byte[] body, string contentType, CancellationToken ct)
        {
            var headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, ct).ConfigureAwait(false);
            if (body.Length > 0)
            {
                await stream.WriteAsync(body, ct).ConfigureAwait(false);
            }

            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        private static string PathOf(string head)
        {
            var parts = head.Split('\n', 2)[0].Trim().Split(' ');
            return parts.Length >= 2 ? parts[1] : string.Empty;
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

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _dir;

        public required AppServices Services { get; init; }
        public required LoopbackHttpServer MediaServer { get; init; }
        public required LoopbackHttpServer GuideServer { get; init; }

        private Fixture(string dir)
        {
            _dir = dir;
        }

        public string Playlist() => $"""
            #EXTM3U
            #EXTINF:-1 tvg-id="canal1" epg-channel-id="canal1" group-title="News",Canal One
            {MediaServer.BaseUrl}/one.wav
            #EXTINF:-1 tvg-id="canal1@fhd" epg-channel-id="canal1@fhd" group-title="News",Canal One FHD
            {MediaServer.BaseUrl}/one.wav
            #EXTINF:-1 tvg-id="canal2" epg-channel-id="canal2" group-title="Docs",Canal Two
            {MediaServer.BaseUrl}/two.wav
            #EXTINF:-1 tvg-id="canal2@schweiz" epg-channel-id="canal2@schweiz" group-title="Docs",Canal Two Schweiz
            {MediaServer.BaseUrl}/two.wav
            #EXTINF:-1 tvg-id="nocat" epg-channel-id="nocat",No Category Channel
            {MediaServer.BaseUrl}/one.wav
            #EXTINF:-1,Radio No Epg
            {MediaServer.BaseUrl}/one.wav
            """;

        public static async Task<Fixture> CreateAsync()
        {
            var dir = Path.Combine(Path.GetTempPath(), "owntv-17-live", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var media = LoopbackHttpServer.StartMedia(LoadWavBytes());
            var guide = LoopbackHttpServer.StartGuide(new Dictionary<string, byte[]>
            {
                ["/guide.xml"] = Encoding.UTF8.GetBytes(GuideXml),
                ["/guide.gz"] = Gzip(Encoding.UTF8.GetBytes(GuideXml)),
                ["/guide.xz"] = Convert.FromBase64String(GuideXmlXzBase64),
                ["/slow.xml"] = Encoding.UTF8.GetBytes(GuideXml),
            });
            var services = await AppServices.CreateAsync(
                Path.Combine(dir, "owntv-core.db"), TestContext.Current.CancellationToken);
            return new Fixture(dir)
            {
                Services = services,
                MediaServer = media,
                GuideServer = guide,
            };
        }

        private static byte[] Gzip(byte[] data)
        {
            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
            {
                gz.Write(data);
            }

            return ms.ToArray();
        }

        private static byte[] LoadWavBytes()
        {
            var existing = Path.Combine(Path.GetTempPath(), "owntv-17-runtime", "media", "movie.wav");
            if (File.Exists(existing))
            {
                return File.ReadAllBytes(existing);
            }

            var dir = Path.Combine(Path.GetTempPath(), "owntv-17-live-media");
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

        public void Observe(string detail)
        {
            try
            {
                var dir = Path.Combine(Path.GetTempPath(), "owntv-17-runtime");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "observations17.txt"),
                    $"{DateTimeOffset.UtcNow:o} {detail}\n");
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            await MediaServer.DisposeAsync();
            await GuideServer.DisposeAsync();
            await Services.DisposeAsync();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    // --- minimal player rig (Synthetic*Tests pattern) ------------------------------------------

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
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(90));
        private nint _parent;
        private nint _child;

        public required MpvPlayer Player { get; init; }
        public required Collector Collector { get; init; }
        public CancellationToken Token => _timeout.Token;

        public static Task<PlayerRig> CreateAsync()
        {
            var player = new MpvPlayer();
            var parent = CreateWindowEx(0, "STATIC", "live17-host", WsPopup, 0, 0, 64, 64, 0, 0, 0, 0);
            var child = CreateWindowEx(0, "STATIC", "live17-mpv", WsChild | WsVisible, 0, 0, 64, 64, parent, 0, 0, 0);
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
    }
}
