using OwnTV.Application.Files;
using OwnTV.Application.Vod;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// SMB Files slice over temp-directory-backed fakes: the fake filesystem maps the source's UNC
/// root onto a temp folder and delegates enumeration to the production <see cref="UncFileSystem"/>
/// (local paths skip its reach probe), then rewrites locations back to UNC form. No real SMB
/// server, network or credentials are involved.
/// </summary>
public sealed class SmbFilesServiceTests
{
    private const string Secret = "s3cr3t-password";

    private sealed class FakeSmbFileSystem(string localRoot, SmbSource source) : ISmbFileSystem
    {
        private readonly UncFileSystem _inner = new();
        private readonly string _localRoot = Path.TrimEndingDirectorySeparator(localRoot);
        private readonly string _uncRoot = source.RootUncPath;

        public int ListCalls { get; private set; }
        public bool FailList { get; set; }

        public async Task<FileListing> ListFolderAsync(string uncPath, CancellationToken ct)
        {
            ListCalls++;
            ct.ThrowIfCancellationRequested();
            if (FailList)
            {
                throw new IOException("unreachable (fake)");
            }

            var localPath = ToLocal(uncPath);
            var listing = await _inner.ListFolderAsync(localPath, ct).ConfigureAwait(false);
            var rewritten = listing.Entries
                .Select(entry => entry with { Location = uncPath.TrimEnd('\\') + entry.Location[localPath.TrimEnd('\\').Length..] })
                .ToList();
            return new FileListing(rewritten);
        }

        public async Task<long?> GetFileSizeAsync(string uncPath, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var localPath = ToLocal(uncPath);
            return await _inner.GetFileSizeAsync(localPath, ct).ConfigureAwait(false);
        }

        private string ToLocal(string uncPath)
        {
            if (!uncPath.StartsWith(_uncRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new DirectoryNotFoundException("unreachable (fake)");
            }

            return _localRoot + uncPath[_uncRoot.Length..];
        }
    }

    private sealed class FakeSessionProvider : ISmbSessionProvider
    {
        public List<string?> Usernames { get; } = [];
        public bool RejectAuth { get; set; }

        public Task EnsureSessionAsync(SmbSource source, SmbCredentials? credentials, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Usernames.Add(credentials?.Username);
            if (RejectAuth)
            {
                throw new SmbAuthenticationException(source.Host, source.Share);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public TempMobileDatabase Temp { get; }
        public string Dir { get; }
        public SmbSource Source { get; }
        public FakeSmbFileSystem FileSystem { get; }
        public FakeSessionProvider Sessions { get; }
        public SmbFilesService Service { get; }
        public long ProfileA { get; }
        public long ProfileB { get; }
        public SmbCredentials Credentials { get; } = new("alice", Secret);

        private Fixture(
            TempMobileDatabase temp, string dir, SmbSource source,
            FakeSmbFileSystem fileSystem, FakeSessionProvider sessions,
            SmbFilesService service, long profileA, long profileB)
        {
            Temp = temp;
            Dir = dir;
            Source = source;
            FileSystem = fileSystem;
            Sessions = sessions;
            Service = service;
            ProfileA = profileA;
            ProfileB = profileB;
        }

        public static async Task<Fixture> CreateAsync()
        {
            var temp = await TempMobileDatabase.CreateAsync();
            var dir = Path.Combine(Path.GetTempPath(), "owntv-smb-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(dir, "Films"));
            Write(Path.Combine(dir, "Films", "b.mkv"), 200);
            Write(Path.Combine(dir, "Films", "A.mp4"), 100);
            Write(Path.Combine(dir, "song.mp3"), 50);
            Write(Path.Combine(dir, "Films", "b.srt"), 10);

            var source = SmbSource.Parse("smb://nas/media");
            var fileSystem = new FakeSmbFileSystem(dir, source);
            var sessions = new FakeSessionProvider();
            var service = new SmbFilesService(new LocalFileProgressStore(temp.Database), fileSystem, sessions);
            var profileA = await SeedProfileAsync(temp.Database, "Profile A");
            var profileB = await SeedProfileAsync(temp.Database, "Profile B");
            return new Fixture(temp, dir, source, fileSystem, sessions, service, profileA, profileB);
        }

        private static void Write(string path, int bytes) => File.WriteAllBytes(path, new byte[bytes]);

        public async ValueTask DisposeAsync()
        {
            Temp.Dispose();
            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { /* best-effort temp cleanup */ }
        }

        private static async Task<long> SeedProfileAsync(MobileDatabase database, string name)
        {
            await using var connection = await database.OpenAsync();
            await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES($name,0,0,0,1) RETURNING id")
                .Bind("$name", name);
            return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    [Fact]
    public async Task List_NavigatesWithUncLocations()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;

        var root = await fixture.Service.ListAsync(fixture.Source, [], fixture.Credentials, ct);
        Assert.Equal(["Films", "song.mp3"], root.Visible(FileSort.Name, false).Select(file => file.Name).ToArray());

        var films = await fixture.Service.ListAsync(fixture.Source, ["Films"], fixture.Credentials, ct);
        var visible = films.Visible(FileSort.Name, false);
        Assert.Equal(["A.mp4", "b.mkv"], visible.Select(file => file.Name).ToArray());
        Assert.Equal(@"\\nas\media\Films\b.mkv", visible.Single(file => file.Name == "b.mkv").Location);
        Assert.Equal([fixture.Credentials.Username, fixture.Credentials.Username], fixture.Sessions.Usernames);
    }

    [Fact]
    public async Task List_InvalidSegmentRejectedBeforeSessionOrFilesystem()
    {
        await using var fixture = await Fixture.CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(
            () => fixture.Service.ListAsync(fixture.Source, ["bad:name"], fixture.Credentials));

        Assert.Empty(fixture.Sessions.Usernames);
        Assert.Equal(0, fixture.FileSystem.ListCalls);
    }

    [Fact]
    public async Task List_UnreachableShare_SurfacesIOException()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.FileSystem.FailList = true;

        var ex = await Assert.ThrowsAsync<IOException>(
            () => fixture.Service.ListAsync(fixture.Source, [], fixture.Credentials));
        Assert.Contains("unreachable", ex.Message);
    }

    [Fact]
    public async Task List_InvalidCredentials_SurfaceWithoutLeakingTheSecret()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Sessions.RejectAuth = true;

        var ex = await Assert.ThrowsAsync<SmbAuthenticationException>(
            () => fixture.Service.ListAsync(fixture.Source, [], fixture.Credentials));

        Assert.DoesNotContain(Secret, ex.Message);
        Assert.DoesNotContain("alice", ex.Message);
        Assert.Equal(0, fixture.FileSystem.ListCalls);
        Assert.DoesNotContain(Secret, fixture.Source.ToString());
    }

    [Fact]
    public async Task List_WithoutCredentials_DoesNotTouchSessionProvider()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.Service.ListAsync(fixture.Source, []);

        Assert.Empty(fixture.Sessions.Usernames);
    }

    [Fact]
    public async Task Open_ResolvesPlaybackUriQueueAndResume()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var films = await fixture.Service.ListAsync(fixture.Source, ["Films"], fixture.Credentials, ct);
        var visible = films.Visible(FileSort.Name, false);
        var selected = visible.Single(file => file.Name == "b.mkv");

        var session = await fixture.Service.OpenAsync(visible, selected, fixture.Source, fixture.ProfileA, fixture.Credentials, ct);

        Assert.Equal("file://nas/media/Films/b.mkv", session.Playback.Url);
        Assert.Equal("b", session.Title);
        Assert.Equal(0, session.StartSeconds);
        Assert.Equal(["A.mp4", "b.mkv"], session.Queue.Select(file => file.Name).ToArray());
        Assert.Null(await fixture.Service.NextAsync(session, fixture.Credentials, ct));

        var first = await fixture.Service.OpenAsync(visible, visible[0], fixture.Source, fixture.ProfileA, fixture.Credentials, ct);
        var next = await fixture.Service.NextAsync(first, fixture.Credentials, ct);
        Assert.NotNull(next);
        Assert.Equal("b.mkv", next.File.Name);
    }

    [Fact]
    public async Task Progress_IsolatedPerProfile_AndSurvivesReopen()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var films = await fixture.Service.ListAsync(fixture.Source, ["Films"], fixture.Credentials, ct);
        var visible = films.Visible(FileSort.Name, false);
        var selected = visible.Single(file => file.Name == "A.mp4");

        var sessionA = await fixture.Service.OpenAsync(visible, selected, fixture.Source, fixture.ProfileA, fixture.Credentials, ct);
        await fixture.Service.SaveProgressAsync(sessionA, new VodPlaybackSnapshot(123_000, 600_000, false), ct);

        var sessionB = await fixture.Service.OpenAsync(visible, selected, fixture.Source, fixture.ProfileB, fixture.Credentials, ct);
        Assert.Equal(0, sessionB.StartSeconds);
        await fixture.Service.SaveProgressAsync(sessionB, new VodPlaybackSnapshot(45_000, 600_000, false), ct);

        // Fresh service + store over the same DB: profile A's resume point is intact.
        var reopened = new SmbFilesService(
            new LocalFileProgressStore(fixture.Temp.Database), fixture.FileSystem, fixture.Sessions);
        var resumedA = await reopened.OpenAsync(visible, selected, fixture.Source, fixture.ProfileA, fixture.Credentials, ct);
        Assert.Equal(123, resumedA.StartSeconds);
    }

    [Fact]
    public async Task Open_MissingShareFile_ThrowsFileNotFound()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var films = await fixture.Service.ListAsync(fixture.Source, ["Films"], fixture.Credentials, ct);
        var visible = films.Visible(FileSort.Name, false);
        var selected = visible.Single(file => file.Name == "A.mp4");
        File.Delete(Path.Combine(fixture.Dir, "Films", "A.mp4"));

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => fixture.Service.OpenAsync(visible, selected, fixture.Source, fixture.ProfileA, fixture.Credentials, ct));
    }

    [Fact]
    public async Task Cancellation_PreCancelledToken_Throws()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Service.ListAsync(fixture.Source, [], fixture.Credentials, cts.Token));
    }
}
