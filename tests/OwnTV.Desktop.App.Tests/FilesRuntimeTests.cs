using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OwnTV.Application.Files;
using OwnTV.Application.Ports;
using OwnTV.Application.Vod;
using OwnTV.Core.Files;
using OwnTV.Desktop.App.Views;
using OwnTV.Player.Mpv;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Phase 17.4 runtime validation (integrated-services seam): a synthetic temp file tree
/// browsed through the real <see cref="FilesNavigationState"/> + <see cref="LocalFilesService"/>
/// over a real temp DB (<see cref="AppServices.LocalFiles"/>), sort choice persisted through
/// the same general-settings mechanism <c>FilesView</c> uses, and playback composed exactly
/// like <c>MainWindow.PlayLocalFileAsync</c>: service session (file URI, resume seconds,
/// queue) → mpv → progress snapshot saved back through the service. The WPF views
/// themselves are covered by the existing offscreen capture harness (regression-run only).
/// Temp trees/DBs only; no personal files, no real DB.
/// </summary>
public sealed class FilesRuntimeTests
{
    private const string UnicodeName = "Filme Ação 🎬 Estreia Mundial — Versão Estendida (Cópia Restaurada 2026).wav";

    [Fact]
    public async Task NavigationAndListing_ComposeOverRealTreeWithSortPersistence()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        var files = fx.Services.LocalFiles;

        // --- navigation composed with real listings ------------------------------------------
        var nav = new FilesNavigationState(fx.Root);
        Assert.Equal(FilesNavigationState.Normalize(fx.Root), nav.CurrentPath);
        Assert.False(nav.CanGoBack);
        Assert.False(nav.Back()); // at root: the shell's Back would take over

        var rootListing = await files.ListAsync(nav.CurrentPath, ct);
        Assert.Contains(rootListing.Entries, e => e.Kind == LocalFileKind.Folder && e.Name == "Films");
        Assert.Contains(rootListing.Entries, e => e.Kind == LocalFileKind.Folder && e.Name == "Series");
        Assert.Contains(rootListing.Entries, e => e.Kind == LocalFileKind.Folder && e.Name == "EmptyDir");

        nav.Enter(fx.FilmsDir);
        Assert.Equal(2, nav.Depth);
        Assert.True(nav.CanGoBack);
        nav.Enter(fx.FilmsDir); // re-entering the current folder is a no-op
        Assert.Equal(2, nav.Depth);

        var filmsListing = await files.ListAsync(nav.CurrentPath, ct);
        // Entries keep sidecars/subtitles (lookups below); Visible rows hide them.
        Assert.Contains(filmsListing.Entries, e => e.Name == "filme.srt" && e.Kind == LocalFileKind.Subtitle);
        Assert.Contains(filmsListing.Entries, e => e.Name == "filme.lrc" && e.Kind == LocalFileKind.AudioSidecar);
        Assert.Contains(filmsListing.Entries, e => e.Name == "cover.jpg" && e.Kind == LocalFileKind.AudioSidecar);
        Assert.DoesNotContain(filmsListing.Entries, e => e.Name == "notes.txt"); // unrecognised ignored
        Assert.DoesNotContain(filmsListing.Entries, e => e.Name.StartsWith(".", StringComparison.Ordinal)); // hidden ignored

        var visible = filmsListing.Visible(FileSort.Name, descending: false);
        Assert.DoesNotContain(visible, e => e.Kind is LocalFileKind.Subtitle or LocalFileKind.AudioSidecar);
        Assert.Contains(visible, e => e.Name == UnicodeName);
        Assert.Equal("Filme Ação 🎬 Estreia Mundial — Versão Estendida (Cópia Restaurada 2026)",
            visible.First(e => e.Name == UnicodeName).Title);

        var clip = filmsListing.Entries.Single(e => e.Name == "clip.mkv");
        Assert.Equal(["clip.srt"], filmsListing.SubtitlesFor(clip).Select(e => e.Name).ToArray());
        var filme = filmsListing.Entries.Single(e => e.Name == "filme.wav");
        Assert.Empty(filmsListing.SubtitlesFor(filme)); // subtitles match video titles only
        Assert.Equal("filme.lrc", filmsListing.AudioLyricsFor(filme)?.Name);
        Assert.Equal("cover.jpg", filmsListing.AudioCover()?.Name);

        // Deeper descent, breadcrumb jump and reset.
        nav.Enter(fx.DeepDir);
        Assert.Equal(3, nav.Depth);
        Assert.Equal(["Films", Path.GetFileName(fx.DeepDir)],
            new[] { FilesNavigationState.LabelFor(nav.Breadcrumbs[1]), FilesNavigationState.LabelFor(nav.Breadcrumbs[2]) });
        var deepListing = await files.ListAsync(nav.CurrentPath, ct);
        Assert.Contains(deepListing.Entries, e => e.Name == "deep.wav");

        nav.JumpTo(0);
        Assert.Equal(1, nav.Depth);
        Assert.Equal(FilesNavigationState.Normalize(fx.Root), nav.CurrentPath);
        Assert.False(nav.CanGoBack);

        nav.Reset(fx.SeriesDir);
        Assert.Equal(1, nav.Depth);
        Assert.Equal(FilesNavigationState.Normalize(fx.SeriesDir), nav.CurrentPath);

        // Duplicate basenames in different folders stay distinct rows (full-path identity).
        var seriesListing = await files.ListAsync(nav.CurrentPath, ct);
        var seriesFilme = seriesListing.Entries.Single(e => e.Name == "filme.wav");
        Assert.NotEqual(filme.Location, seriesFilme.Location);
        Assert.NotEqual(filme.SizeBytes, seriesFilme.SizeBytes); // different synthetic durations

        // Empty folder: a valid, empty listing (the view's Empty state input).
        var emptyListing = await files.ListAsync(fx.EmptyDir, ct);
        Assert.Empty(emptyListing.Entries);
        Assert.Equal(0, emptyListing.ItemCount());

        // --- sort orders over the controlled SortDir -------------------------------------------
        var sortListing = await files.ListAsync(fx.SortDir, ct);
        Assert.Equal(
            ["ZFolder", "a-first.mp4", "b-second.mp3", "c-third.mp4"],
            sortListing.Visible(FileSort.Name, descending: false).Select(e => e.Name).ToArray());
        Assert.Equal(
            ["ZFolder", "c-third.mp4", "b-second.mp3", "a-first.mp4"],
            sortListing.Visible(FileSort.Name, descending: true).Select(e => e.Name).ToArray()); // folders stay first
        Assert.Equal(
            ["ZFolder", "a-first.mp4", "b-second.mp3", "c-third.mp4"],
            sortListing.Visible(FileSort.Size, descending: false).Select(e => e.Name).ToArray()); // 100 < 200 < 300
        Assert.Equal(
            ["ZFolder", "c-third.mp4", "b-second.mp3", "a-first.mp4"],
            sortListing.Visible(FileSort.Date, descending: false).Select(e => e.Name).ToArray()); // 2024-01-03, -02, -01 → wait: ascending = oldest first
        Assert.Equal(
            ["ZFolder", "b-second.mp3", "a-first.mp4", "c-third.mp4"],
            sortListing.Visible(FileSort.Type, descending: false).Select(e => e.Name).ToArray()); // mp3 < mp4, name tiebreak

        fx.Observe("navigation+listing composed over real tree; sort orders verified (name/size/date/type)");

        // --- sort choice persisted through the general-settings mechanism FilesView uses ----------
        await fx.Services.SaveGeneralSettingAsync(
            "files_sort", FileSort.Date.ToString().ToLowerInvariant(), ct);
        await fx.Services.SaveGeneralSettingAsync("files_sort_descending", true, ct);
        Assert.Equal("date", fx.Services.GeneralSettings.Get("files_sort"));
        Assert.True(fx.Services.GeneralSettings.GetBool("files_sort_descending"));

        var reopened = await fx.ReopenAsync(ct);
        Assert.Equal("date", reopened.GeneralSettings.Get("files_sort"));
        Assert.True(reopened.GeneralSettings.GetBool("files_sort_descending"));
        fx.Observe("files_sort=desc/date persisted via general settings and survived reopen");
    }

    [Fact]
    public async Task ListingErrors_DeletedFolderRetryAndDeletedFileOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        var files = fx.Services.LocalFiles;
        var profileA = fx.Services.CurrentProfile?.Id ?? 1;

        var empty = await files.ListAsync(fx.EmptyDir, ct);
        Assert.Empty(empty.Entries);

        // Folder deleted mid-session: the typed DirectoryNotFoundException the view
        // catches (IOException family) to show its error + Retry state.
        Directory.Delete(fx.EmptyDir);
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => files.ListAsync(fx.EmptyDir, ct));

        // Retry recovery: recreating the folder makes the same call succeed again.
        Directory.CreateDirectory(fx.EmptyDir);
        var recovered = await files.ListAsync(fx.EmptyDir, ct);
        Assert.Empty(recovered.Entries);
        fx.Observe("deleted folder -> DirectoryNotFoundException; recreated folder lists again (retry seam)");

        // Invalid inputs are typed argument errors, not crashes.
        await Assert.ThrowsAsync<ArgumentException>(() => files.ListAsync("", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => files.ListAsync("relative/path", ct));

        // File deleted between listing and open: FileNotFoundException through OpenAsync,
        // and no bogus progress row is created by the failed open.
        var listing = await files.ListAsync(fx.FilmsDir, ct);
        var visible = listing.Visible(FileSort.Name, descending: false);
        var doomed = visible.First(e => e.Name == "filme.wav");
        File.Delete(doomed.Location);
        await Assert.ThrowsAsync<FileNotFoundException>(
            () => files.OpenAsync(visible, doomed, profileA, ct));
        var progress = await files.ObserveProgressAsync(profileA, ct);
        Assert.False(progress.ContainsKey(doomed.Location));

        // Only audio/video can be opened; folders are a typed refusal.
        var folder = visible.First(e => e.Kind == LocalFileKind.Folder);
        await Assert.ThrowsAsync<ArgumentException>(
            () => files.OpenAsync(visible, folder, profileA, ct));
        fx.Observe("deleted file -> FileNotFoundException on open, no progress row; folder open refused");
    }

    [Fact]
    public async Task PlaybackSession_ResumeQueueProfileIsolationAndDelete()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        var files = fx.Services.LocalFiles;
        var profileA = fx.Services.CurrentProfile?.Id ?? 1;
        var profileB = (await fx.Services.Profiles.CreateAsync("Second17Files", isKids: false, null, ct)).Id;

        var listing = await files.ListAsync(fx.FilmsDir, ct);
        var visible = listing.Visible(FileSort.Name, descending: false);
        var unicode = visible.First(e => e.Name == UnicodeName);

        // --- session resolution (PlayLocalFileAsync input): URI, queue, resume -------------------
        var watch = Stopwatch.StartNew();
        var session = await files.OpenAsync(visible, unicode, profileA, ct);
        Assert.Equal(profileA, session.ProfileId); // captured at open
        Assert.Equal(0, session.StartSeconds); // nothing stored yet
        Assert.StartsWith("file:", session.Playback.Url, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(unicode.Location, new Uri(session.Playback.Url).LocalPath);
        // Audio selection queues audio only (Core playLocalFiles rule), in browse order.
        Assert.All(session.Queue, f => Assert.Equal(LocalFileKind.Audio, f.Kind));
        Assert.Equal(unicode.Location, session.Queue[session.QueueIndex].Location);

        // --- real playback of the temp WAV through the session's file URI -------------------------
        await using var rig = await PlayerRig.CreateAsync();
        await rig.Player.OpenAsync(new PlaybackRequest(
            session.Playback.Url, "OwnTV17Test/1.0", null, session.StartSeconds, session.Title,
            IsLive: false), rig.Token);
        var playing = await rig.WaitForAsync(
            s => s.Position >= TimeSpan.FromSeconds(6) && s.Error is null,
            "local file playing past the 5s near-start store rule", TimeSpan.FromSeconds(30));
        var snapshot = new VodPlaybackSnapshot(
            (long)playing.Position.TotalMilliseconds, (long)playing.Duration.TotalMilliseconds, false);
        Assert.True(snapshot.DurationMs > snapshot.PositionMs + 2_000,
            $"snapshot too close to the end for a progress row: {snapshot}");
        // Exactly what MainWindow.SaveLocalFileProgress does with a player snapshot.
        await files.SaveProgressAsync(session, snapshot, ct);
        await rig.Player.StopAsync(rig.Token);
        watch.Stop();

        var progressA = await files.ObserveProgressAsync(profileA, ct);
        Assert.Equal(snapshot.PositionMs, progressA[unicode.Location].PositionMs);
        Assert.Equal(snapshot.DurationMs, progressA[unicode.Location].DurationMs);
        Assert.Empty(await files.ObserveProgressAsync(profileB, ct)); // A invisible to B
        fx.Observe($"playback+save in {watch.ElapsedMilliseconds}ms: pos={snapshot.PositionMs}ms dur={snapshot.DurationMs}ms");

        // --- resume: reopening the same file for A seeks; for B it starts at zero -----------------
        var resumed = await files.OpenAsync(visible, unicode, profileA, ct);
        Assert.Equal(snapshot.PositionMs / 1000, resumed.StartSeconds);
        var freshForB = await files.OpenAsync(visible, unicode, profileB, ct);
        Assert.Equal(0, freshForB.StartSeconds);
        Assert.Equal(profileB, freshForB.ProfileId);

        await rig.Player.OpenAsync(new PlaybackRequest(
            resumed.Playback.Url, "OwnTV17Test/1.0", null, resumed.StartSeconds, resumed.Title,
            IsLive: false), rig.Token);
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(5.5) && s.Error is null,
            "resumed local file near saved position", TimeSpan.FromSeconds(25));
        await rig.Player.StopAsync(rig.Token);

        // --- queue Next advances within the captured session; queue end returns null ----------------
        var next = await files.NextAsync(resumed, ct);
        Assert.NotNull(next);
        Assert.Equal(profileA, next.ProfileId); // profile captured by the original session
        Assert.Equal("filme.wav", next.File.Name);
        await rig.Player.OpenAsync(new PlaybackRequest(
            next.Playback.Url, "OwnTV17Test/1.0", null, next.StartSeconds, next.Title,
            IsLive: false), rig.Token);
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(0.2) && s.Error is null,
            "next queued file playing", TimeSpan.FromSeconds(25));
        await rig.Player.StopAsync(rig.Token);
        Assert.Null(await files.NextAsync(next, ct));

        // Video selection queues audio + video (contrast with the audio-only queue above).
        var clip = visible.First(e => e.Name == "clip.mkv");
        var videoSession = await files.OpenAsync(visible, clip, profileA, ct);
        Assert.Contains(videoSession.Queue, f => f.Kind == LocalFileKind.Video);
        Assert.Contains(videoSession.Queue, f => f.Kind == LocalFileKind.Audio);
        fx.Observe($"queue: audio-next=[{next.File.Name}] end=null; video selection queues audio+video ({videoSession.Queue.Count} items)");

        // --- delete: file + own-profile progress go; other profile's row for same path stays -----
        var filmeWav = visible.First(e => e.Name == "filme.wav");
        var sessionB = await files.OpenAsync(visible, filmeWav, profileB, ct);
        await files.SaveProgressAsync(sessionB, new VodPlaybackSnapshot(6_000, 12_000, false), ct);
        Assert.Contains(filmeWav.Location, (await files.ObserveProgressAsync(profileB, ct)).Keys);

        var sessionAOnFilme = await files.OpenAsync(visible, filmeWav, profileA, ct);
        await files.SaveProgressAsync(sessionAOnFilme, new VodPlaybackSnapshot(7_000, 12_000, false), ct);

        Assert.True(await files.DeleteAsync(filmeWav, profileA, ct));
        Assert.False(File.Exists(filmeWav.Location));
        Assert.False((await files.ObserveProgressAsync(profileA, ct)).ContainsKey(filmeWav.Location));
        Assert.Contains(filmeWav.Location, (await files.ObserveProgressAsync(profileB, ct)).Keys);
        Assert.False(await files.DeleteAsync(filmeWav, profileA, ct)); // vanished file refused

        var folder = visible.First(e => e.Kind == LocalFileKind.Folder);
        Assert.False(await files.DeleteAsync(folder, profileA, ct)); // folders refused

        // Reopen (new service instances over the same temp DB): B's surviving row persists,
        // A's deletion persists, and the unicode file's resume row is still intact.
        var reopened = await fx.ReopenAsync(ct);
        Assert.Contains(filmeWav.Location, (await reopened.LocalFiles.ObserveProgressAsync(profileB, ct)).Keys);
        Assert.False((await reopened.LocalFiles.ObserveProgressAsync(profileA, ct)).ContainsKey(filmeWav.Location));
        Assert.Equal(snapshot.PositionMs / 1000,
            (await reopened.LocalFiles.OpenAsync(
                (await reopened.LocalFiles.ListAsync(fx.FilmsDir, ct)).Visible(FileSort.Name, false),
                (await reopened.LocalFiles.ListAsync(fx.FilmsDir, ct)).Entries.First(e => e.Name == UnicodeName),
                profileA, ct)).StartSeconds);
        fx.Observe("delete own-profile-only verified; other profile row + resume survived reopen");
    }

    // --- fixture ------------------------------------------------------------------------------------

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _dir;

        public AppServices Services { get; private set; }
        public string Root { get; }
        public string FilmsDir => Path.Combine(Root, "Films");
        public string DeepDir => Path.Combine(Root, "Films", "SubDeep");
        public string SeriesDir => Path.Combine(Root, "Series");
        public string EmptyDir => Path.Combine(Root, "EmptyDir");
        public string SortDir => Path.Combine(Root, "SortDir");

        private Fixture(string dir, AppServices services)
        {
            _dir = dir;
            Services = services;
            Root = Path.Combine(dir, "tree");
        }

        public static async Task<Fixture> CreateAsync()
        {
            var dir = Path.Combine(Path.GetTempPath(), "owntv-17-files", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var services = await AppServices.CreateAsync(
                Path.Combine(dir, "owntv-core.db"), TestContext.Current.CancellationToken);
            var fx = new Fixture(dir, services);
            fx.BuildTree();
            return fx;
        }

        private void BuildTree()
        {
            var wav12 = LoadWavBytes(seconds: 12);
            var wav6 = LoadWavBytes(seconds: 6);

            Directory.CreateDirectory(FilmsDir);
            Directory.CreateDirectory(DeepDir);
            Directory.CreateDirectory(SeriesDir);
            Directory.CreateDirectory(EmptyDir);
            Directory.CreateDirectory(SortDir);

            // Films: playable audio (12s and 6s), a video-named wav-content clip + srt,
            // audio sidecars, an ignored text file and a hidden file.
            File.WriteAllBytes(Path.Combine(FilmsDir, "filme.wav"), wav12);
            File.WriteAllBytes(Path.Combine(FilmsDir, UnicodeName), wav12);
            File.WriteAllBytes(Path.Combine(FilmsDir, "clip.mkv"), wav12);
            File.WriteAllText(Path.Combine(FilmsDir, "clip.srt"), "1\n00:00:00,000 --> 00:00:01,000\nOlá\n");
            File.WriteAllText(Path.Combine(FilmsDir, "filme.srt"), "1\n00:00:00,000 --> 00:00:01,000\nSub\n");
            File.WriteAllText(Path.Combine(FilmsDir, "filme.lrc"), "[00:00.00] letra\n");
            File.WriteAllBytes(Path.Combine(FilmsDir, "cover.jpg"), [0xFF, 0xD8, 0xFF, 0xD9]);
            File.WriteAllText(Path.Combine(FilmsDir, "notes.txt"), "ignorável\n");
            File.WriteAllBytes(Path.Combine(FilmsDir, ".hidden.wav"), wav6);
            File.WriteAllBytes(Path.Combine(DeepDir, "deep.wav"), wav6);

            // Series: duplicate basename "filme.wav" with a different size/duration.
            File.WriteAllBytes(Path.Combine(SeriesDir, "filme.wav"), wav6);
            File.WriteAllBytes(Path.Combine(SeriesDir, "ep1.mkv"), wav6);

            // SortDir: distinct sizes and modification dates; folder leads even descending.
            Directory.CreateDirectory(Path.Combine(SortDir, "ZFolder"));
            WriteSized(Path.Combine(SortDir, "a-first.mp4"), 100, new DateTime(2024, 1, 3, 12, 0, 0, DateTimeKind.Utc));
            WriteSized(Path.Combine(SortDir, "b-second.mp3"), 200, new DateTime(2024, 1, 2, 12, 0, 0, DateTimeKind.Utc));
            WriteSized(Path.Combine(SortDir, "c-third.mp4"), 300, new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        }

        private static void WriteSized(string path, int bytes, DateTime modifiedUtc)
        {
            File.WriteAllBytes(path, new byte[bytes]);
            File.SetLastWriteTimeUtc(path, modifiedUtc);
        }

        private static byte[] LoadWavBytes(int seconds)
        {
            var dir = Path.Combine(Path.GetTempPath(), "owntv-17-files-media");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"movie{seconds}s.wav");
            if (!File.Exists(path))
            {
                const int sampleRate = 8000;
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
            }

            return File.ReadAllBytes(path);
        }

        /// <summary>Disposes the current services and creates fresh instances over the same temp DB.</summary>
        public async Task<AppServices> ReopenAsync(CancellationToken ct)
        {
            await Services.DisposeAsync();
            Services = await AppServices.CreateAsync(Path.Combine(_dir, "owntv-core.db"), ct);
            return Services;
        }

        public void Observe(string detail)
        {
            try
            {
                var dir = Path.Combine(Path.GetTempPath(), "owntv-17-runtime");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "observations17-4.txt"),
                    $"{DateTimeOffset.UtcNow:o} {detail}\n");
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    // --- minimal player rig (17.1/17.2/17.3 pattern) -------------------------------------------------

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
            var parent = CreateWindowEx(0, "STATIC", "files17-host", WsPopup, 0, 0, 64, 64, 0, 0, 0, 0);
            var child = CreateWindowEx(0, "STATIC", "files17-mpv", WsChild | WsVisible, 0, 0, 64, 64, parent, 0, 0, 0);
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
