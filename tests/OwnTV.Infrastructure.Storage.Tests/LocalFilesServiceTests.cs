using OwnTV.Application.Files;
using OwnTV.Application.Vod;
using OwnTV.Core.Files;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Local-files vertical slice (Core 1.0.73): listing/classification/sorting, playback-session
/// resolution with queue, per-profile progress/resume through LocalFileProgressStore, deletion
/// guards and error states. Synthetic temp files and temp DBs only.
/// </summary>
public sealed class LocalFilesServiceTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        public TempMobileDatabase Temp { get; }
        public string Dir { get; }
        public long ProfileA { get; }
        public long ProfileB { get; }
        public LocalFilesService Service { get; }

        private Fixture(TempMobileDatabase temp, string dir, long profileA, long profileB, LocalFilesService service)
        {
            Temp = temp;
            Dir = dir;
            ProfileA = profileA;
            ProfileB = profileB;
            Service = service;
        }

        public static async Task<Fixture> CreateAsync()
        {
            var temp = await TempMobileDatabase.CreateAsync();
            var dir = Path.Combine(Path.GetTempPath(), "owntv-files-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var profileA = await SeedProfileAsync(temp.Database, "Profile A");
            var profileB = await SeedProfileAsync(temp.Database, "Profile B");
            var service = new LocalFilesService(new LocalFileProgressStore(temp.Database));
            return new Fixture(temp, dir, profileA, profileB, service);
        }

        public async ValueTask DisposeAsync()
        {
            Temp.Dispose();
            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { /* temp cleanup best-effort */ }
        }

        public string WriteFile(string name, int bytes)
        {
            var path = Path.Combine(Dir, name);
            File.WriteAllBytes(path, new byte[bytes]);
            return path;
        }

        private static async Task<long> SeedProfileAsync(MobileDatabase database, string name)
        {
            await using var connection = await database.OpenAsync();
            await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES($name,0,0,0,1) RETURNING id")
                .Bind("$name", name);
            return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static async Task<(Fixture Fixture, FileListing Listing)> CreatePopulatedAsync()
    {
        var fixture = await Fixture.CreateAsync();
        Directory.CreateDirectory(Path.Combine(fixture.Dir, "Films"));
        fixture.WriteFile("b.mkv", 200);
        fixture.WriteFile("A.mp4", 100);
        fixture.WriteFile("song.mp3", 50);
        fixture.WriteFile("b.srt", 10);
        fixture.WriteFile("song.lrc", 10);
        fixture.WriteFile("cover.jpg", 10);
        fixture.WriteFile("notes.txt", 10);
        fixture.WriteFile(".hidden.mkv", 10);
        var listing = await fixture.Service.ListAsync(fixture.Dir);
        return (fixture, listing);
    }

    [Fact]
    public async Task List_ClassifiesHidesSidecarsAndSortsFoldersFirst()
    {
        var (fixture, listing) = await CreatePopulatedAsync();
        await using var _ = fixture;

        Assert.Equal(7, listing.Entries.Count); // films/, A.mp4, b.mkv, song.mp3, b.srt, song.lrc, cover.jpg
        Assert.Equal(4, listing.ItemCount());   // folder + 2 video + audio; sidecars/subs are not rows

        var visible = listing.Visible(FileSort.Name, descending: false);
        Assert.Equal(
            ["Films", "A.mp4", "b.mkv", "song.mp3"],
            visible.Select(file => file.Name).ToArray());

        var descending = listing.Visible(FileSort.Name, descending: true);
        Assert.Equal(
            ["Films", "song.mp3", "b.mkv", "A.mp4"],
            descending.Select(file => file.Name).ToArray());

        var bySize = listing.Visible(FileSort.Size, descending: false);
        Assert.Equal(
            ["Films", "song.mp3", "A.mp4", "b.mkv"],
            bySize.Select(file => file.Name).ToArray());
    }

    [Fact]
    public async Task List_SidecarLookupsMatchByTitle()
    {
        var (fixture, listing) = await CreatePopulatedAsync();
        await using var _ = fixture;

        var video = listing.Entries.Single(file => file.Name == "b.mkv");
        var audio = listing.Entries.Single(file => file.Name == "song.mp3");

        Assert.Equal(["b.srt"], listing.SubtitlesFor(video).Select(file => file.Name).ToArray());
        Assert.Empty(listing.SubtitlesFor(audio));
        Assert.Equal("song.lrc", listing.AudioLyricsFor(audio)?.Name);
        Assert.Equal("cover.jpg", listing.AudioCover()?.Name);
    }

    [Fact]
    public async Task List_MissingFolderAndFileAsFolder_Throw()
    {
        await using var fixture = await Fixture.CreateAsync();
        var filePath = fixture.WriteFile("lonely.mkv", 8);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(
            () => fixture.Service.ListAsync(Path.Combine(fixture.Dir, "does-not-exist")));

        var ex = await Record.ExceptionAsync(() => fixture.Service.ListAsync(filePath));
        Assert.True(ex is IOException or UnauthorizedAccessException, $"Unexpected exception: {ex}");

        await Assert.ThrowsAsync<ArgumentException>(
            () => fixture.Service.ListAsync("relative/path"));
    }

    [Fact]
    public async Task Open_ValidFile_ResolvesFileUriQueueAndNoResumeInitially()
    {
        var (fixture, listing) = await CreatePopulatedAsync();
        await using var _ = fixture;
        var ct = CancellationToken.None;
        var visible = listing.Visible(FileSort.Name, descending: false);
        var selected = visible.Single(file => file.Name == "b.mkv");

        var session = await fixture.Service.OpenAsync(visible, selected, fixture.ProfileA, ct);

        Assert.Equal(new Uri(selected.Location).AbsoluteUri, session.Playback.Url);
        Assert.Equal("b", session.Title);
        Assert.Equal(0, session.StartSeconds);
        Assert.Equal(["A.mp4", "b.mkv", "song.mp3"], session.Queue.Select(file => file.Name).ToArray());
        Assert.Equal(1, session.QueueIndex);

        var next = await fixture.Service.NextAsync(session, ct);
        Assert.NotNull(next);
        Assert.Equal("song.mp3", next.File.Name);
        Assert.Null(await fixture.Service.NextAsync(next, ct));
    }

    [Fact]
    public async Task Open_MissingFile_ThrowsFileNotFound()
    {
        await using var fixture = await Fixture.CreateAsync();
        var path = fixture.WriteFile("gone.mkv", 10);
        var listing = await fixture.Service.ListAsync(fixture.Dir);
        var entry = listing.Entries.Single();
        File.Delete(path);

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => fixture.Service.OpenAsync(listing.Visible(FileSort.Name, false), entry, fixture.ProfileA));
    }

    [Fact]
    public async Task Open_InvalidSelection_Throws()
    {
        var (fixture, listing) = await CreatePopulatedAsync();
        await using var _ = fixture;
        var visible = listing.Visible(FileSort.Name, descending: false);
        var folder = visible.Single(file => file.Kind == LocalFileKind.Folder);

        await Assert.ThrowsAsync<ArgumentException>(
            () => fixture.Service.OpenAsync(visible, folder, fixture.ProfileA));

        var outsider = new LocalFile(Path.Combine(fixture.Dir, "elsewhere.mkv"), "elsewhere.mkv", LocalFileKind.Video, 10);
        await Assert.ThrowsAsync<ArgumentException>(
            () => fixture.Service.OpenAsync(visible, outsider, fixture.ProfileA));
    }

    [Fact]
    public async Task Progress_RoundTrip_ResumeAfterReopen_AndSizeChangeInvalidates()
    {
        var (fixture, listing) = await CreatePopulatedAsync();
        await using var _ = fixture;
        var ct = CancellationToken.None;
        var visible = listing.Visible(FileSort.Name, descending: false);
        var selected = visible.Single(file => file.Name == "A.mp4");

        var session = await fixture.Service.OpenAsync(visible, selected, fixture.ProfileA, ct);
        await fixture.Service.SaveProgressAsync(session, new VodPlaybackSnapshot(123_000, 600_000, false), ct);

        // Reopen with a fresh service/store over the same DB file.
        var reopened = new LocalFilesService(new LocalFileProgressStore(fixture.Temp.Database));
        var resumed = await reopened.OpenAsync(visible, selected, fixture.ProfileA, ct);
        Assert.Equal(123, resumed.StartSeconds);

        // A different file size (the file was replaced) invalidates the resume point.
        File.WriteAllBytes(selected.Location, new byte[999]);
        var afterReplace = await reopened.OpenAsync(visible, selected, fixture.ProfileA, ct);
        Assert.Equal(0, afterReplace.StartSeconds);
    }

    [Fact]
    public async Task Progress_TwoProfilesAreIsolated()
    {
        var (fixture, listing) = await CreatePopulatedAsync();
        await using var _ = fixture;
        var ct = CancellationToken.None;
        var visible = listing.Visible(FileSort.Name, descending: false);
        var selected = visible.Single(file => file.Name == "b.mkv");

        var sessionA = await fixture.Service.OpenAsync(visible, selected, fixture.ProfileA, ct);
        await fixture.Service.SaveProgressAsync(sessionA, new VodPlaybackSnapshot(200_000, 600_000, false), ct);

        var sessionB = await fixture.Service.OpenAsync(visible, selected, fixture.ProfileB, ct);
        Assert.Equal(0, sessionB.StartSeconds);
        await fixture.Service.SaveProgressAsync(sessionB, new VodPlaybackSnapshot(50_000, 600_000, false), ct);

        var reopenedA = await fixture.Service.OpenAsync(visible, selected, fixture.ProfileA, ct);
        Assert.Equal(200, reopenedA.StartSeconds);
    }

    [Fact]
    public async Task Progress_NearStartAndNearEnd_SaveDeletesTheRow()
    {
        var (fixture, listing) = await CreatePopulatedAsync();
        await using var _ = fixture;
        var ct = CancellationToken.None;
        var visible = listing.Visible(FileSort.Name, descending: false);
        var selected = visible.Single(file => file.Name == "A.mp4");
        var session = await fixture.Service.OpenAsync(visible, selected, fixture.ProfileA, ct);

        await fixture.Service.SaveProgressAsync(session, new VodPlaybackSnapshot(123_000, 600_000, false), ct);
        Assert.Equal(123, sessionStart(await fixture.Service.OpenAsync(visible, selected, fixture.ProfileA, ct)));

        await fixture.Service.SaveProgressAsync(session, new VodPlaybackSnapshot(3_000, 600_000, false), ct);
        Assert.Equal(0, sessionStart(await fixture.Service.OpenAsync(visible, selected, fixture.ProfileA, ct)));

        await fixture.Service.SaveProgressAsync(session, new VodPlaybackSnapshot(300_000, 600_000, false), ct);
        await fixture.Service.SaveProgressAsync(session, new VodPlaybackSnapshot(600_000, 600_000, EndReached: true), ct);
        Assert.Equal(0, sessionStart(await fixture.Service.OpenAsync(visible, selected, fixture.ProfileA, ct)));
    }

    private static long sessionStart(LocalFilesService.PlaybackSession session) => session.StartSeconds;

    [Fact]
    public async Task Delete_RemovesFileAndOnlyThatProfilesProgress()
    {
        var (fixture, listing) = await CreatePopulatedAsync();
        await using var _ = fixture;
        var ct = CancellationToken.None;
        var visible = listing.Visible(FileSort.Name, descending: false);
        var selected = visible.Single(file => file.Name == "b.mkv");

        var sessionA = await fixture.Service.OpenAsync(visible, selected, fixture.ProfileA, ct);
        await fixture.Service.SaveProgressAsync(sessionA, new VodPlaybackSnapshot(100_000, 600_000, false), ct);
        var sessionB = await fixture.Service.OpenAsync(visible, selected, fixture.ProfileB, ct);
        await fixture.Service.SaveProgressAsync(sessionB, new VodPlaybackSnapshot(100_000, 600_000, false), ct);

        Assert.True(await fixture.Service.DeleteAsync(selected, fixture.ProfileA, ct));
        Assert.False(File.Exists(selected.Location));

        var observedA = await fixture.Service.ObserveProgressAsync(fixture.ProfileA, ct);
        var observedB = await fixture.Service.ObserveProgressAsync(fixture.ProfileB, ct);
        Assert.False(observedA.ContainsKey(selected.Location));
        Assert.True(observedB.ContainsKey(selected.Location));
    }

    [Fact]
    public async Task Delete_StaleListingSizeAndNonMediaKindsAreRefused()
    {
        var (fixture, listing) = await CreatePopulatedAsync();
        await using var _ = fixture;
        var ct = CancellationToken.None;
        var video = listing.Entries.Single(file => file.Name == "A.mp4");
        var subtitle = listing.Entries.Single(file => file.Name == "b.srt");
        var folder = listing.Entries.Single(file => file.Kind == LocalFileKind.Folder);

        Assert.False(await fixture.Service.DeleteAsync(subtitle, fixture.ProfileA, ct));
        Assert.False(await fixture.Service.DeleteAsync(folder, fixture.ProfileA, ct));

        File.WriteAllBytes(video.Location, new byte[1234]); // grew since the listing
        Assert.False(await fixture.Service.DeleteAsync(video, fixture.ProfileA, ct));
        Assert.True(File.Exists(video.Location));
    }

    [Fact]
    public async Task Cancellation_PreCancelledToken_Throws()
    {
        var (fixture, listing) = await CreatePopulatedAsync();
        await using var _ = fixture;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var visible = listing.Visible(FileSort.Name, descending: false);
        var selected = visible.Single(file => file.Name == "A.mp4");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Service.ListAsync(fixture.Dir, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Service.OpenAsync(visible, selected, fixture.ProfileA, cts.Token));
    }
}
