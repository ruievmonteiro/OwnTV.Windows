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
using OwnTV.Application.Ports;
using OwnTV.Core.Domain;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Player.Mpv;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Phase 17.6 runtime validation (integrated-services seam via
/// <c>AppServices.CreateAsync(databasePath)</c> on an isolated temp DB, plus the real mpv
/// engine for the playback scenario): profile A plays a seeded synthetic movie, writes
/// progress/history/favorite/track-preferences under its captured profile id, the shell
/// switches to profile B MID-playback through the real <c>ProfileManager.SwitchAsync</c>
/// seam, late progress callbacks carrying A's captured id must still land only in A,
/// B's own writes stay B's, and returning to A finds everything intact. Also: profile
/// lifecycle guards, per-profile server configs against a fake credential vault, and a
/// gated-import cancellation racing a profile switch. Temp DBs only; no real servers.
/// </summary>
public sealed class ProfilesRuntimeTests
{
    [Fact]
    public async Task MidPlaybackSwitch_LateCallbacksStayInCapturedProfileA()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        await fx.SeedCatalogAsync(ct);

        var services = fx.Services;
        var library = services.VodLibrary;
        var store = services.VodLibraryStore;
        var profileA = services.CurrentProfile?.Id ?? 1;
        Assert.Equal(profileA, library.ProfileId);
        var profileB = (await services.Profiles.CreateAsync("Second17", isKids: false, null, ct)).Id;

        var alpha = (await services.VodQuery.ListAsync(new VodFilter(VodKind.Movie, Search: "alpha"), ct)).Single();
        var itemKey = alpha.Key.Value;

        await using var rig = await PlayerRig.CreateAsync();

        // --- 1) playback starts in A; the session captures A (14.2 semantics) -------------------
        var capturedProfileId = library.ProfileId;
        Assert.Equal(profileA, capturedProfileId);
        await rig.Player.OpenAsync(new PlaybackRequest(
            alpha.StreamUrl, "OwnTV17Test/1.0", null, null, alpha.Name,
            IsLive: false, HttpHeaders: "X-Test: prof17"), rig.Token);
        var playing = await rig.WaitForAsync(
            s => s.Position >= TimeSpan.FromSeconds(5.5) && s.Error is null,
            "profile A playback running", TimeSpan.FromSeconds(30));

        // mpv reports this loopback WAV's duration late/estimated; keep the snapshot inside
        // the played range and clear of the store's near-start (<5s) / near-end (<2s left) rules.
        var posMs = Math.Min((long)playing.Position.TotalMilliseconds, 6_500);
        var durMs = Math.Max((long)playing.Duration.TotalMilliseconds, 12_000);
        await library.SaveProgressAsync(itemKey, posMs, durMs, capturedProfileId, ct);
        await library.RecordHistoryAsync(alpha, capturedProfileId, ct);
        await library.SetFavoriteAsync(alpha, true, capturedProfileId, ct);
        await services.PlaybackTrackPrefs.SetAudioLangAsync(capturedProfileId, itemKey, "en", ct);
        await services.PlaybackTrackPrefs.SetSubtitleLangAsync(capturedProfileId, itemKey, "pt", ct);
        Assert.Equal(posMs, (await store.GetProgressAsync(profileA, itemKey, ct))?.PositionMs);
        fx.Observe($"A playback running (pos={posMs}ms); A progress/history/favorite/track-prefs written");

        // --- 2) switch to B MID-playback (player still running) -----------------------------------
        Assert.True(await services.Profiles.SwitchAsync(profileB, null, ct));
        await fx.WaitForProfileSettledAsync(profileB, ct);
        Assert.Equal(profileB, services.CurrentProfile?.Id);
        Assert.Null(rig.Collector.Latest?.Error); // playback itself uninterrupted by the switch

        // Late progress/history/track callbacks from A's still-running session land in A only.
        // (10.2s clears the >=10s resume rule in GetResumeSecondsAsync.)
        await library.SaveProgressAsync(itemKey, 10_200, 12_000, capturedProfileId, ct);
        await library.RecordHistoryAsync(alpha, capturedProfileId, ct);
        await services.PlaybackTrackPrefs.SetSubtitleLangAsync(capturedProfileId, itemKey, "pt", ct);

        // B's own writes during the same playback.
        await library.SetFavoriteAsync(alpha, true, profileB, ct);
        await library.RecordHistoryAsync(alpha, profileB, ct);
        await services.PlaybackTrackPrefs.SetAudioLangAsync(profileB, itemKey, "de", ct);

        Assert.Null(await store.GetProgressAsync(profileB, itemKey, ct)); // B got NO progress from A
        Assert.Equal(10_200, (await store.GetProgressAsync(profileA, itemKey, ct))?.PositionMs);
        Assert.Contains(itemKey, await store.ListHistoryAsync(profileA, VodKind.Movie, 100, ct));
        Assert.Contains(itemKey, await store.ListHistoryAsync(profileB, VodKind.Movie, 100, ct)); // B's own row
        Assert.True(await library.IsFavoriteAsync(alpha.Key, profileA, ct));
        Assert.True(await library.IsFavoriteAsync(alpha.Key, profileB, ct)); // independent rows, both present
        var tracksA = await services.PlaybackTrackPrefs.GetTracksAsync(profileA, itemKey, ct);
        Assert.Equal("en", tracksA.AudioLang);
        Assert.Equal("pt", tracksA.SubtitleLang);
        var tracksB = await services.PlaybackTrackPrefs.GetTracksAsync(profileB, itemKey, ct);
        Assert.Equal("de", tracksB.AudioLang);
        Assert.Null(tracksB.SubtitleLang); // A's subtitle pick never leaked into B
        fx.Observe("switched to B mid-playback: late A callbacks landed in A only; B writes stayed in B");

        await rig.Player.StopAsync(rig.Token);

        // --- 3) back to A: everything intact -------------------------------------------------------
        Assert.True(await services.Profiles.SwitchAsync(profileA, null, ct));
        await fx.WaitForProfileSettledAsync(profileA, ct);
        Assert.Equal(10_200, (await store.GetProgressAsync(profileA, itemKey, ct))?.PositionMs);
        Assert.Equal(10, await library.GetResumeSecondsAsync(itemKey, profileA, ct));
        Assert.Contains(itemKey, await store.ListHistoryAsync(profileA, VodKind.Movie, 100, ct));
        Assert.True(await library.IsFavoriteAsync(alpha.Key, profileA, ct));
        var tracksBack = await services.PlaybackTrackPrefs.GetTracksAsync(profileA, itemKey, ct);
        Assert.Equal(("en", "pt"), (tracksBack.AudioLang, tracksBack.SubtitleLang));

        var snapshot = await library.LoadAsync(VodKind.Movie, "", "", VodSort.Name, ct);
        Assert.Contains(itemKey, snapshot.Favorites);
        Assert.Equal(10_200, snapshot.Progress[itemKey].PositionMs);
        fx.Observe("back in A: progress=10200ms resume=10s history/favorite/track-prefs intact");

        // --- 4) mutate in B: toggle B's favorite off; A remains untouched --------------------------
        Assert.True(await services.Profiles.SwitchAsync(profileB, null, ct));
        await fx.WaitForProfileSettledAsync(profileB, ct);
        await library.SetFavoriteAsync(alpha, false, profileB, ct);
        Assert.False(await library.IsFavoriteAsync(alpha.Key, profileB, ct));
        Assert.True(await library.IsFavoriteAsync(alpha.Key, profileA, ct)); // explicit-profile read, no switch needed

        Assert.True(await services.Profiles.SwitchAsync(profileA, null, ct));
        await fx.WaitForProfileSettledAsync(profileA, ct);
        Assert.True(await library.IsFavoriteAsync(alpha.Key, profileA, ct));
        fx.Observe("mutation in B (favorite off) left A's favorite/progress/history intact");
    }

    [Fact]
    public async Task ProfileLifecycle_GuardsRenamePinKidsInheritanceAndDeleteCurrent()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        await fx.SeedCatalogAsync(ct);
        var services = fx.Services;

        var profiles = await services.Profiles.ListAsync(ct);
        var defaultProfile = Assert.Single(profiles);
        var profileA = defaultProfile.Id;

        // Last-profile deletion guard.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => services.Profiles.DeleteAsync(profileA, ct));
        Assert.Single(await services.Profiles.ListAsync(ct));

        // Creation + switch: new profile sees the same shared catalog, owns no library state.
        var profileB = (await services.Profiles.CreateAsync("Second17", isKids: false, null, ct)).Id;
        Assert.True(await services.Profiles.SwitchAsync(profileB, null, ct));
        await fx.WaitForProfileSettledAsync(profileB, ct);
        var titlesForB = await services.VodQuery.ListAsync(
            new VodFilter(VodKind.Movie, ProfileId: profileB), ct);
        Assert.Single(titlesForB); // sources/catalog are shared by design
        Assert.Empty(await services.VodLibraryStore.ListFavoritesAsync(profileB, VodKind.Movie, ct));
        Assert.Empty(await services.VodLibraryStore.ListHistoryAsync(profileB, VodKind.Movie, 100, ct));

        // Rename via UpdateAsync: works, uniqueness and length guards enforced.
        await services.Profiles.UpdateAsync(profileB, "Bee Renamed", false, null, changePin: false, ct);
        Assert.Equal("Bee Renamed", (await services.Profiles.ListAsync(ct)).Single(p => p.Id == profileB).Name);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.Profiles.UpdateAsync(profileB, defaultProfile.Name, false, null, changePin: false, ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            services.Profiles.UpdateAsync(profileB, new string('x', 33), false, null, changePin: false, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.Profiles.CreateAsync("bee renamed", isKids: false, null, ct)); // case-insensitive uniqueness

        // PIN-guarded profile: wrong PIN refuses and leaves the current profile untouched.
        var kids = await services.Profiles.CreateAsync("Kids17", isKids: true, "1234", ct);
        Assert.True(await services.Profiles.VerifyAsync(kids.Id, "1234", ct));
        Assert.False(await services.Profiles.SwitchAsync(kids.Id, "0000", ct));
        Assert.Equal(profileB, (await services.Profiles.CurrentAsync(ct))?.Id);

        Assert.True(await services.Profiles.SwitchAsync(kids.Id, "1234", ct));
        await fx.WaitForProfileSettledAsync(kids.Id, ct);
        Assert.True(services.VodLibrary.KidsOnly); // kids context applied on switch

        // Deleting the CURRENT profile: survivor becomes current (first remaining).
        var expectedSurvivor = (await services.Profiles.ListAsync(ct)).First(p => p.Id != kids.Id).Id;
        await services.Profiles.DeleteAsync(kids.Id, ct);
        Assert.Equal(expectedSurvivor, (await services.Profiles.CurrentAsync(ct))?.Id);
        await fx.WaitForProfileSettledAsync(expectedSurvivor, ct);
        Assert.False(services.VodLibrary.KidsOnly);

        // Nonexistent deletion is a typed refusal.
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => services.Profiles.DeleteAsync(999_999, ct));

        fx.Observe("lifecycle: last-profile guard, shared-catalog inheritance, rename/pin/kids guards, delete-current survivor");
    }

    [Fact]
    public async Task ServerConfigs_PerProfileVisibilityWithFakeVault()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        var profileA = fx.Services.CurrentProfile?.Id ?? 1;
        var profileB = (await fx.Services.Profiles.CreateAsync("Second17", isKids: false, null, ct)).Id;

        var vault = new FakeCredentialStore();
        var service = new OwnTV.Application.Files.RemoteServerConfigService(
            new MobileRemoteServerConfigStore(fx.Services.MobileDatabase), vault);

        var dav = await service.CreateWebDavAsync(
            profileA, WebDavSource.Parse("http://127.0.0.1:9/media", "alice"),
            new WebDavCredentials("alice", "dav-secret-17"), ct);
        var jelly = await service.CreateJellyfinAsync(
            profileA, "http://127.0.0.1:9", "user-1", "alice", "device-1", "jelly-token-17", ct);

        // Own profile lists/resolves its configs (+ secret via the vault).
        Assert.Equal(2, (await service.ListAsync(profileA, ct: ct)).Count);
        Assert.Equal("dav-secret-17",
            (await service.ResolveWebDavCredentialsAsync(profileA, dav.Id, ct)).Password);
        Assert.Equal("jelly-token-17",
            (await service.ResolveJellyfinSessionAsync(profileA, jelly.Id, ct)).AccessToken);

        // Other profile sees nothing and cannot resolve/remove A's configs.
        Assert.Empty(await service.ListAsync(profileB, ct: ct));
        Assert.Null(await service.GetAsync(profileB, dav.Id, ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.ResolveWebDavCredentialsAsync(profileB, dav.Id, ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.RemoveAsync(profileB, dav.Id, ct));
        Assert.Equal(2, (await service.ListAsync(profileA, ct: ct)).Count); // A untouched by B's attempts
        Assert.Equal("dav-secret-17",
            (await service.ResolveWebDavCredentialsAsync(profileA, dav.Id, ct)).Password);

        // Removal in A deletes config + vault secret; B never had anything.
        await service.RemoveAsync(profileA, dav.Id, ct);
        Assert.Empty(await service.ListAsync(profileA, RemoteServerKind.WebDav, ct));
        Assert.Null(await vault.GetAsync(dav.CredentialTarget, ct));
        Assert.Single(await service.ListAsync(profileA, ct: ct)); // jellyfin config remains

        // Store reopen: fresh service instances over the same temp DB still see A's config
        // (rows persist in SQLite; the fake vault instance is process-local by design).
        var reopened = await fx.ReopenAsync(ct);
        var service2 = new OwnTV.Application.Files.RemoteServerConfigService(
            new MobileRemoteServerConfigStore(reopened.MobileDatabase), vault);
        var afterReopen = await service2.ListAsync(profileA, ct: ct);
        Assert.Single(afterReopen);
        Assert.Equal(jelly.Id, afterReopen[0].Id);

        fx.Observe("server configs per-profile (fake vault): A-only visibility/resolve/remove; persisted across reopen");
    }

    [Fact]
    public async Task GatedImport_CancelledAfterProfileSwitch_CatalogUnchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        await fx.SeedCatalogAsync(ct);
        var baselineMovies = await fx.Services.VodQuery.CountAsync(VodKind.Movie, "", "", ct: ct);
        Assert.Equal(1, baselineMovies);

        var profileB = (await fx.Services.Profiles.CreateAsync("Second17", isKids: false, null, ct)).Id;

        var gated = new GatedStream();
        using var importCts = new CancellationTokenSource();
        var importTask = fx.Services.PlaylistImporter.ImportAllAsync(
            new PlaylistImportRequest("Gated17", SourceUrl: "http://127.0.0.1/gated.m3u", Content: gated),
            null, importCts.Token);

        // Deterministic rendezvous: the import is blocked inside its first stream read.
        await gated.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Switch profiles while the sync-like import is in flight, then cancel it.
        Assert.True(await fx.Services.Profiles.SwitchAsync(profileB, null, ct));
        await fx.WaitForProfileSettledAsync(profileB, ct);
        importCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => importTask);

        // Atomicity: the cancelled import changed nothing; the switch context stands.
        Assert.Equal(baselineMovies,
            await fx.Services.VodQuery.CountAsync(VodKind.Movie, "", "", ct: ct));
        Assert.Equal(profileB, fx.Services.VodLibrary.ProfileId);
        Assert.Equal(profileB, fx.Services.CurrentProfile?.Id);
        fx.Observe("gated import cancelled after mid-import profile switch: catalog unchanged (1 movie), B context intact");
    }

    // --- fake credential vault ------------------------------------------------------------------------------------------------

    private sealed class FakeCredentialStore : ICredentialStore
    {
        private readonly Dictionary<string, (string? UserName, string Secret)> _values = new(StringComparer.Ordinal);

        public Task SetAsync(string target, string? userName, string secret, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _values[target] = (userName, secret);
            return Task.CompletedTask;
        }

        public Task<string?> GetAsync(string target, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<string?>(_values.TryGetValue(target, out var entry) ? entry.Secret : null);
        }

        public Task DeleteAsync(string target, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _values.Remove(target);
            return Task.CompletedTask;
        }
    }

    /// <summary>Stream whose first async read blocks until the caller's token cancels.</summary>
    private sealed class GatedStream : Stream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // --- loopback media server (17.1-17.5 pattern, minimal) --------------------------------------------------------------------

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

    // --- fixture -------------------------------------------------------------------------------------------------------------

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _dir;
        private readonly LoopbackMediaServer _media;
        private readonly byte[] _wav;

        public AppServices Services { get; private set; }
        public string DbPath => Path.Combine(_dir, "owntv-core.db");

        private Fixture(string dir, AppServices services, LoopbackMediaServer media, byte[] wav)
        {
            _dir = dir;
            Services = services;
            _media = media;
            _wav = wav;
        }

        public static async Task<Fixture> CreateAsync()
        {
            var dir = Path.Combine(Path.GetTempPath(), "owntv-17-profiles", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var wav = LoadWavBytes();
            var media = LoopbackMediaServer.Start(wav);
            var services = await AppServices.CreateAsync(
                Path.Combine(dir, "owntv-core.db"), TestContext.Current.CancellationToken);
            return new Fixture(dir, services, media, wav);
        }

        public async Task SeedCatalogAsync(CancellationToken ct)
        {
            var result = await Services.PlaylistImporter.ImportVodAsync(
                new VodImportRequest("Synthetic17Prof", VodKind.Movie, ReplaceExisting: true)
                {
                    Content = new MemoryStream(Encoding.UTF8.GetBytes($"""
                        #EXTM3U
                        #EXTINF:-1 type="vod" group-title="Films",alpha film
                        {_media.BaseUrl}/movie-alpha.wav
                        """)),
                }, ct);
            Assert.Equal(1, result.Titles);
        }

        /// <summary>Polls until the async profile-apply completes for the expected profile.</summary>
        public async Task WaitForProfileSettledAsync(long profileId, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (Services.VodLibrary.ProfileId == profileId && Services.CurrentProfile?.Id == profileId)
                {
                    return;
                }

                await Task.Delay(50, ct);
            }

            throw new TimeoutException(
                $"Profile {profileId} did not settle (VodLibrary.ProfileId={Services.VodLibrary.ProfileId}, Current={Services.CurrentProfile?.Id}).");
        }

        public async Task<AppServices> ReopenAsync(CancellationToken ct)
        {
            await Services.DisposeAsync();
            Services = await AppServices.CreateAsync(DbPath, ct);
            return Services;
        }

        private static byte[] LoadWavBytes()
        {
            var existing = Path.Combine(Path.GetTempPath(), "owntv-17-runtime", "media", "movie.wav");
            if (File.Exists(existing))
            {
                return File.ReadAllBytes(existing);
            }

            var dir = Path.Combine(Path.GetTempPath(), "owntv-17-profiles-media");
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
                File.AppendAllText(Path.Combine(dir, "observations17-6.txt"),
                    $"{DateTimeOffset.UtcNow:o} {detail}\n");
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            await _media.DisposeAsync();
            await Services.DisposeAsync();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    // --- minimal player rig (17.1-17.5 pattern) ------------------------------------------------------------------------------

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
            var parent = CreateWindowEx(0, "STATIC", "prof17-host", WsPopup, 0, 0, 64, 64, 0, 0, 0, 0);
            var child = CreateWindowEx(0, "STATIC", "prof17-mpv", WsChild | WsVisible, 0, 0, 64, 64, parent, 0, 0, 0);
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
