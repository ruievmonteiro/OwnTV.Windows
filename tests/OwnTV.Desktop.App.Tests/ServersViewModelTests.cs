using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using OwnTV.Application.Files;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Views;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Servers view-model state transitions (15.2) over temp DBs and fake transports:
/// test-connection outcomes (connected / auth failed / connection failed / missing credential),
/// segment navigation, edit-without-password keeping the stored secret, remove flow and
/// per-profile isolation. No real vault, network or servers.
/// </summary>
public sealed class ServersViewModelTests
{
    private const string Secret = "synthetic-secret-15-2";

    private sealed class FakeCredentialStore : ICredentialStore
    {
        public Dictionary<string, (string? UserName, string Secret)> Secrets { get; } = new(StringComparer.Ordinal);

        public Task SetAsync(string target, string? userName, string secret, CancellationToken ct)
        {
            Secrets[target] = (userName, secret);
            return Task.CompletedTask;
        }

        public Task<string?> GetAsync(string target, CancellationToken ct) =>
            Task.FromResult(Secrets.TryGetValue(target, out var entry) ? entry.Secret : null);

        public Task DeleteAsync(string target, CancellationToken ct)
        {
            Secrets.Remove(target);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSmbSessionProvider : ISmbSessionProvider
    {
        public bool RejectAuth { get; set; }

        public Task EnsureSessionAsync(SmbSource source, SmbCredentials? credentials, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (RejectAuth)
            {
                throw new SmbAuthenticationException(source.Host, source.Share);
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>Maps the fake share root onto a temp directory (same approach as the 14.4A tests).</summary>
    private sealed class FakeSmbFileSystem(string localRoot, SmbSource source) : ISmbFileSystem
    {
        private readonly UncFileSystem _inner = new();
        private readonly string _localRoot = Path.TrimEndingDirectorySeparator(localRoot);
        private readonly string _uncRoot = source.RootUncPath;

        public int ListCalls { get; private set; }
        public bool Unreachable { get; set; }

        public async Task<FileListing> ListFolderAsync(string uncPath, CancellationToken ct)
        {
            ListCalls++;
            ct.ThrowIfCancellationRequested();
            if (Unreachable)
            {
                throw new IOException("unreachable (fake)");
            }

            var localPath = ToLocal(uncPath);
            var listing = await _inner.ListFolderAsync(localPath, ct).ConfigureAwait(false);
            var rewritten = listing.Entries
                .Select(entry => entry with
                {
                    Location = uncPath.TrimEnd('\\') + entry.Location[localPath.TrimEnd('\\').Length..],
                })
                .ToList();
            return new FileListing(rewritten);
        }

        public Task<long?> GetFileSizeAsync(string uncPath, CancellationToken ct) =>
            _inner.GetFileSizeAsync(ToLocal(uncPath), ct);

        private string ToLocal(string uncPath) =>
            _uncRoot.Length <= uncPath.Length && uncPath.StartsWith(_uncRoot, StringComparison.OrdinalIgnoreCase)
                ? _localRoot + uncPath[_uncRoot.Length..]
                : throw new DirectoryNotFoundException("unreachable (fake)");
    }

    private sealed class FakeWebDavHandler : HttpMessageHandler
    {
        public int? ForcedStatus { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (ForcedStatus is { } status)
            {
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
            }

            const string body = """
                <?xml version="1.0"?>
                <D:multistatus xmlns:D="DAV:">
                  <D:response><D:href>/media/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop></D:propstat></D:response>
                  <D:response><D:href>/media/movie.mkv</D:href><D:propstat><D:prop><D:getcontentlength>1234</D:getcontentlength></D:prop></D:propstat></D:response>
                </D:multistatus>
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MultiStatus)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/xml"),
            });
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required string Dir { get; init; }
        public required SmbSource SmbSource { get; init; }
        public required RemoteServerConfigService Configs { get; init; }
        public required FakeCredentialStore Vault { get; init; }
        public required FakeSmbFileSystem SmbFs { get; init; }
        public required FakeSmbSessionProvider SmbSessions { get; init; }
        public required FakeWebDavHandler DavHandler { get; init; }
        public required ServersViewModel ViewModel { get; init; }
        public required long ProfileA { get; init; }
        public required long ProfileB { get; init; }
        public required MobileDatabase Database { get; init; }

        public static async Task<Fixture> CreateAsync()
        {
            var dir = Path.Combine(Path.GetTempPath(), "owntv-servers-vm-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(dir, "Films"));
            File.WriteAllBytes(Path.Combine(dir, "Films", "b.mkv"), new byte[200]);
            File.WriteAllBytes(Path.Combine(dir, "song.mp3"), new byte[50]);

            var dbPath = Path.Combine(Path.GetTempPath(), "owntv-servers-vm-" + Guid.NewGuid().ToString("N") + ".db");
            var database = new MobileDatabase(dbPath);
            await database.MigrateAsync(TestContext.Current.CancellationToken);
            var profileA = await SeedProfileAsync(database, "Profile A");
            var profileB = await SeedProfileAsync(database, "Profile B");

            var vault = new FakeCredentialStore();
            var configs = new RemoteServerConfigService(new MobileRemoteServerConfigStore(database), vault);
            var smbSource = new SmbSource("nas", "media", [], "alice", Encrypted: false);
            var smbFs = new FakeSmbFileSystem(dir, smbSource);
            var smbSessions = new FakeSmbSessionProvider();
            var progressStore = new LocalFileProgressStore(database);
            var davHandler = new FakeWebDavHandler();
            var viewModel = new ServersViewModel(
                configs,
                new SmbFilesService(progressStore, smbFs, smbSessions),
                new WebDavFilesService(progressStore, new WebDavFileSystem(new HttpClient(davHandler))),
                new JellyfinLibraryService(new JellyfinClient(new HttpClient(davHandler), new HttpClient(davHandler)), progressStore),
                new JellyfinCatalogSyncer(database, new JellyfinClient(new HttpClient(davHandler), new HttpClient(davHandler)),
                    new MobileRemoteServerConfigStore(database), vault));
            return new Fixture
            {
                Dir = dir,
                SmbSource = smbSource,
                Configs = configs,
                Vault = vault,
                SmbFs = smbFs,
                SmbSessions = smbSessions,
                DavHandler = davHandler,
                ViewModel = viewModel,
                ProfileA = profileA,
                ProfileB = profileB,
                Database = database,
            };
        }

        public async ValueTask DisposeAsync()
        {
            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { /* best-effort */ }
            await Task.CompletedTask;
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
    public async Task Smb_TestConnection_ConnectedListsRoot_ThenNavigatesFolders()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var created = await fixture.Configs.CreateSmbAsync(
            fixture.ProfileA, fixture.SmbSource, new SmbCredentials("alice", Secret), ct);
        await fixture.ViewModel.LoadAsync(fixture.ProfileA, ct);
        fixture.ViewModel.Select(created);

        await fixture.ViewModel.TestConnectionAsync(ct);

        Assert.Equal(ServerTestState.Connected, fixture.ViewModel.TestState);
        Assert.Equal(["Films", "song.mp3"],
            fixture.ViewModel.Listing!.Visible(FileSort.Name, false).Select(file => file.Name).ToArray());

        var folder = fixture.ViewModel.Listing!.Entries.Single(file => file.Kind == LocalFileKind.Folder);
        await fixture.ViewModel.EnterFolderAsync(folder, ct);
        Assert.Equal(["Films"], fixture.ViewModel.Segments);
        Assert.Equal(["b.mkv"],
            fixture.ViewModel.Listing!.Visible(FileSort.Name, false).Select(file => file.Name).ToArray());

        Assert.True(await fixture.ViewModel.BackAsync(ct));
        Assert.Empty(fixture.ViewModel.Segments);
        Assert.False(await fixture.ViewModel.BackAsync(ct));
    }

    [Fact]
    public async Task Smb_TestConnection_AuthFailedAndMissingCredentialAreDistinct()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var created = await fixture.Configs.CreateSmbAsync(
            fixture.ProfileA, fixture.SmbSource, new SmbCredentials("alice", Secret), ct);
        await fixture.ViewModel.LoadAsync(fixture.ProfileA, ct);
        fixture.ViewModel.Select(created);

        fixture.SmbSessions.RejectAuth = true;
        await fixture.ViewModel.TestConnectionAsync(ct);
        Assert.Equal(ServerTestState.AuthenticationFailed, fixture.ViewModel.TestState);

        fixture.SmbSessions.RejectAuth = false;
        await fixture.ViewModel.RemoveSelectedCredentialsAsync(ct);
        var callsBefore = fixture.SmbFs.ListCalls;
        await fixture.ViewModel.TestConnectionAsync(ct);
        Assert.Equal(ServerTestState.MissingCredential, fixture.ViewModel.TestState);
        Assert.Equal(callsBefore, fixture.SmbFs.ListCalls); // nothing reached the share without a credential
    }

    [Fact]
    public async Task Smb_TestConnection_Unreachable_IsConnectionFailed()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var created = await fixture.Configs.CreateSmbAsync(
            fixture.ProfileA, fixture.SmbSource, new SmbCredentials("alice", Secret), ct);
        await fixture.ViewModel.LoadAsync(fixture.ProfileA, ct);
        fixture.ViewModel.Select(created);
        fixture.SmbFs.Unreachable = true;

        await fixture.ViewModel.TestConnectionAsync(ct);

        Assert.Equal(ServerTestState.ConnectionFailed, fixture.ViewModel.TestState);
    }

    [Fact]
    public async Task WebDav_TestConnection_401IsAuthFailed_200IsConnected()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = WebDavSource.Parse("http://dav.test/media", "alice");
        var created = await fixture.Configs.CreateWebDavAsync(
            fixture.ProfileA, source, new WebDavCredentials("alice", Secret), ct);
        await fixture.ViewModel.LoadAsync(fixture.ProfileA, ct);
        fixture.ViewModel.Select(created);

        fixture.DavHandler.ForcedStatus = 401;
        await fixture.ViewModel.TestConnectionAsync(ct);
        Assert.Equal(ServerTestState.AuthenticationFailed, fixture.ViewModel.TestState);

        fixture.DavHandler.ForcedStatus = null;
        await fixture.ViewModel.TestConnectionAsync(ct);
        Assert.Equal(ServerTestState.Connected, fixture.ViewModel.TestState);
        Assert.Contains(fixture.ViewModel.Listing!.Entries, file => file.Name == "movie.mkv");
    }

    [Fact]
    public async Task EditWithoutPassword_KeepsStoredCredential_AtServiceSeam()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var created = await fixture.Configs.CreateSmbAsync(
            fixture.ProfileA, fixture.SmbSource, new SmbCredentials("alice", Secret), ct);
        await fixture.ViewModel.LoadAsync(fixture.ProfileA, ct);
        fixture.ViewModel.Select(created);

        // Blank password on edit = credentials null at the VM seam.
        await fixture.ViewModel.SaveSmbAsync(fixture.SmbSource with { Share = "media2" }, credentials: null, created.Id, ct);
        await fixture.ViewModel.ReloadAfterSaveAsync(created.Id, ct);

        var resolved = await fixture.Configs.ResolveSmbCredentialsAsync(fixture.ProfileA, created.Id, ct);
        Assert.Equal(Secret, resolved.Password);
        Assert.Equal("media2", fixture.ViewModel.Servers.Single().Share);
    }

    [Fact]
    public async Task RemoveFlow_DeletesConfigAndCredential()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var created = await fixture.Configs.CreateSmbAsync(
            fixture.ProfileA, fixture.SmbSource, new SmbCredentials("alice", Secret), ct);
        await fixture.ViewModel.LoadAsync(fixture.ProfileA, ct);
        fixture.ViewModel.Select(created);

        await fixture.ViewModel.RemoveSelectedAsync(ct);

        Assert.Empty(fixture.ViewModel.Servers);
        Assert.Empty(fixture.Vault.Secrets);
    }

    [Fact]
    public async Task Load_ProfileSwitch_ExposesOnlyThatProfilesServers()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var a = await fixture.Configs.CreateSmbAsync(
            fixture.ProfileA, fixture.SmbSource, new SmbCredentials("alice", Secret), ct);
        var b = await fixture.Configs.CreateSmbAsync(
            fixture.ProfileB, fixture.SmbSource, new SmbCredentials("alice", Secret), ct);

        await fixture.ViewModel.LoadAsync(fixture.ProfileA, ct);
        Assert.Equal(a.Id, Assert.Single(fixture.ViewModel.Servers).Id);

        await fixture.ViewModel.LoadAsync(fixture.ProfileB, ct);
        Assert.Equal(b.Id, Assert.Single(fixture.ViewModel.Servers).Id);
        Assert.Equal(b.Id, fixture.ViewModel.Selected!.Id);
    }

    [Fact]
    public async Task SyncSelected_NonJellyfinSelection_IsNoOp()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var created = await fixture.Configs.CreateSmbAsync(
            fixture.ProfileA, fixture.SmbSource, new SmbCredentials("alice", Secret), ct);
        await fixture.ViewModel.LoadAsync(fixture.ProfileA, ct);
        fixture.ViewModel.Select(created);

        Assert.Null(await fixture.ViewModel.SyncSelectedAsync(ct));
    }

    [Fact]
    public async Task Jellyfin_TestConnection_MissingCredentialWithoutToken()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var created = await fixture.Configs.CreateJellyfinAsync(
            fixture.ProfileA, "http://dav.test:8096", userId: "user-1", username: "alice",
            deviceId: "device-1", accessToken: null, ct);
        await fixture.ViewModel.LoadAsync(fixture.ProfileA, ct);
        fixture.ViewModel.Select(created);

        await fixture.ViewModel.TestConnectionAsync(ct);

        Assert.Equal(ServerTestState.MissingCredential, fixture.ViewModel.TestState);
    }
}
