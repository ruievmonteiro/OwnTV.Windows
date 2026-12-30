using OwnTV.Application.Files;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Secure server-config persistence (15.1): non-sensitive config per profile in windows_meta,
/// secrets only in a fake in-memory credential store (the real Windows vault is never touched
/// in tests). Temp DBs only.
/// </summary>
public sealed class RemoteServerConfigServiceTests
{
    private const string SecretA = "smb-secret-alpha-1";
    private const string SecretB = "smb-secret-bravo-2";
    private const string DavSecret = "webdav-secret-3";
    private const string JellyfinToken = "jellyfin-token-4";

    private sealed class FakeCredentialStore : ICredentialStore
    {
        public Dictionary<string, (string? UserName, string Secret)> Secrets { get; } = new(StringComparer.Ordinal);
        public bool FailWrites { get; set; }

        public Task SetAsync(string target, string? userName, string secret, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (FailWrites)
            {
                throw new CredentialStoreException("Credential store write failed (win32 5).");
            }

            Secrets[target] = (userName, secret);
            return Task.CompletedTask;
        }

        public Task<string?> GetAsync(string target, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Secrets.TryGetValue(target, out var entry) ? entry.Secret : null);
        }

        public Task DeleteAsync(string target, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Secrets.Remove(target);
            return Task.CompletedTask;
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public TempMobileDatabase Temp { get; }
        public FakeCredentialStore Vault { get; }
        public RemoteServerConfigService Service { get; }
        public long ProfileA { get; }
        public long ProfileB { get; }

        private Fixture(TempMobileDatabase temp, FakeCredentialStore vault, RemoteServerConfigService service, long profileA, long profileB)
        {
            Temp = temp;
            Vault = vault;
            Service = service;
            ProfileA = profileA;
            ProfileB = profileB;
        }

        public static async Task<Fixture> CreateAsync()
        {
            var temp = await TempMobileDatabase.CreateAsync();
            var vault = new FakeCredentialStore();
            var service = CreateService(temp.Database, vault);
            var profileA = await SeedProfileAsync(temp.Database, "Profile A");
            var profileB = await SeedProfileAsync(temp.Database, "Profile B");
            return new Fixture(temp, vault, service, profileA, profileB);
        }

        public static RemoteServerConfigService CreateService(MobileDatabase database, FakeCredentialStore vault) =>
            new(new MobileRemoteServerConfigStore(database), vault);

        public async ValueTask DisposeAsync() => Temp.Dispose();

        /// <summary>Every windows_meta value concatenated — the seam where a plaintext leak would show.</summary>
        public async Task<string> RawMetaValuesAsync()
        {
            await using var connection = await Temp.Database.OpenAsync();
            await using var command = connection.Command("SELECT `key` || '=' || `value` FROM windows_meta");
            var values = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                values.Add(reader.GetString(0));
            }

            return string.Join("\n", values);
        }

        private static async Task<long> SeedProfileAsync(MobileDatabase database, string name)
        {
            await using var connection = await database.OpenAsync();
            await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES($name,0,0,0,1) RETURNING id")
                .Bind("$name", name);
            return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static SmbSource Smb() => new("nas", "media", ["Films"], "alice", Encrypted: false);

    [Fact]
    public async Task Smb_CreateListResolve_SecretLivesOnlyInTheVault()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;

        var created = await fixture.Service.CreateSmbAsync(
            fixture.ProfileA, Smb(), new SmbCredentials("alice", SecretA), ct);

        var listed = await fixture.Service.ListAsync(fixture.ProfileA, ct: ct);
        var config = Assert.Single(listed);
        Assert.Equal(created.Id, config.Id);
        Assert.Equal("nas", config.Host);
        Assert.Equal(RemoteServerKind.Smb, config.Kind);

        var resolved = await fixture.Service.ResolveSmbCredentialsAsync(fixture.ProfileA, created.Id, ct);
        Assert.Equal("alice", resolved.Username);
        Assert.Equal(SecretA, resolved.Password);
        Assert.Equal(RemoteServerConfig.CredentialTargetFor(RemoteServerKind.Smb, fixture.ProfileA, created.Id),
            Assert.Single(fixture.Vault.Secrets).Key);

        Assert.DoesNotContain(SecretA, await fixture.RawMetaValuesAsync());
        Assert.DoesNotContain(SecretA, config.ToString());
    }

    [Fact]
    public async Task Smb_EditRotatesCredential_AndEditWithoutCredentialsKeepsIt()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var created = await fixture.Service.CreateSmbAsync(
            fixture.ProfileA, Smb(), new SmbCredentials("alice", SecretA), ct);

        await fixture.Service.EditSmbAsync(fixture.ProfileA, created.Id, Smb(), credentials: null, ct);
        Assert.Equal(SecretA,
            (await fixture.Service.ResolveSmbCredentialsAsync(fixture.ProfileA, created.Id, ct)).Password);

        var renamed = Smb() with { Share = "media2" };
        await fixture.Service.EditSmbAsync(
            fixture.ProfileA, created.Id, renamed, new SmbCredentials("alice", SecretB), ct);
        var resolved = await fixture.Service.ResolveSmbCredentialsAsync(fixture.ProfileA, created.Id, ct);
        Assert.Equal(SecretB, resolved.Password);
        Assert.Equal("media2", (await fixture.Service.GetAsync(fixture.ProfileA, created.Id, ct))!.Share);
        Assert.DoesNotContain(SecretB, await fixture.RawMetaValuesAsync());
    }

    [Fact]
    public async Task RemoveCredentials_KeepsConfig_ResolveFailsSecretFree()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var created = await fixture.Service.CreateSmbAsync(
            fixture.ProfileA, Smb(), new SmbCredentials("alice", SecretA), ct);

        await fixture.Service.RemoveCredentialsAsync(fixture.ProfileA, created.Id, ct);

        Assert.NotNull(await fixture.Service.GetAsync(fixture.ProfileA, created.Id, ct));
        var ex = await Assert.ThrowsAsync<CredentialMissingException>(
            () => fixture.Service.ResolveSmbCredentialsAsync(fixture.ProfileA, created.Id, ct));
        Assert.DoesNotContain(SecretA, ex.Message);
        Assert.Empty(fixture.Vault.Secrets);
    }

    [Fact]
    public async Task RemoveSource_DeletesConfigAndCredential()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var created = await fixture.Service.CreateSmbAsync(
            fixture.ProfileA, Smb(), new SmbCredentials("alice", SecretA), ct);

        await fixture.Service.RemoveAsync(fixture.ProfileA, created.Id, ct);

        Assert.Null(await fixture.Service.GetAsync(fixture.ProfileA, created.Id, ct));
        Assert.Empty(fixture.Vault.Secrets);
        Assert.DoesNotContain(SecretA, await fixture.RawMetaValuesAsync());
    }

    [Fact]
    public async Task TwoProfiles_ConfigsAndSecretsAreIsolated()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;

        var a = await fixture.Service.CreateSmbAsync(fixture.ProfileA, Smb(), new SmbCredentials("alice", SecretA), ct);
        var b = await fixture.Service.CreateSmbAsync(fixture.ProfileB, Smb(), new SmbCredentials("alice", SecretB), ct);
        Assert.NotEqual(a.Id, b.Id);
        Assert.NotEqual(a.CredentialTarget, b.CredentialTarget);

        Assert.Equal(a.Id, Assert.Single(await fixture.Service.ListAsync(fixture.ProfileA, ct: ct)).Id);
        Assert.Equal(b.Id, Assert.Single(await fixture.Service.ListAsync(fixture.ProfileB, ct: ct)).Id);
        Assert.Equal(SecretA,
            (await fixture.Service.ResolveSmbCredentialsAsync(fixture.ProfileA, a.Id, ct)).Password);
        Assert.Equal(SecretB,
            (await fixture.Service.ResolveSmbCredentialsAsync(fixture.ProfileB, b.Id, ct)).Password);

        await fixture.Service.RemoveAsync(fixture.ProfileA, a.Id, ct);
        Assert.Equal(SecretB,
            (await fixture.Service.ResolveSmbCredentialsAsync(fixture.ProfileB, b.Id, ct)).Password);
    }

    [Fact]
    public async Task WebDav_CreateEditResolve_RoundTrip()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var source = WebDavSource.Parse("https://dav.test/media", "alice");

        var created = await fixture.Service.CreateWebDavAsync(
            fixture.ProfileA, source, new WebDavCredentials("alice", DavSecret), ct);
        Assert.Equal("https://dav.test/media", created.BaseUrl);

        var moved = WebDavSource.Parse("https://dav.test/new-base", "alice");
        await fixture.Service.EditWebDavAsync(fixture.ProfileA, created.Id, moved, credentials: null, ct);
        Assert.Equal("https://dav.test/new-base",
            (await fixture.Service.GetAsync(fixture.ProfileA, created.Id, ct))!.BaseUrl);

        var resolved = await fixture.Service.ResolveWebDavCredentialsAsync(fixture.ProfileA, created.Id, ct);
        Assert.Equal(DavSecret, resolved.Password);
        Assert.DoesNotContain(DavSecret, await fixture.RawMetaValuesAsync());
        Assert.DoesNotContain(DavSecret, resolved.ToString());
    }

    [Fact]
    public async Task Jellyfin_CreateResolveSession_TokenOnlyInVault()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;

        var created = await fixture.Service.CreateJellyfinAsync(
            fixture.ProfileA, "http://dav.test:8096", userId: "user-1", username: "alice",
            deviceId: "device-1", accessToken: JellyfinToken, ct);

        var session = await fixture.Service.ResolveJellyfinSessionAsync(fixture.ProfileA, created.Id, ct);
        Assert.Equal("user-1", session.UserId);
        Assert.Equal("device-1", session.DeviceId);
        Assert.Equal(JellyfinToken, session.AccessToken);
        Assert.DoesNotContain(JellyfinToken, session.ToString());
        Assert.DoesNotContain(JellyfinToken, await fixture.RawMetaValuesAsync());
    }

    [Fact]
    public async Task Reopen_NewInstancesSameDbAndVault_RestoreConfigAndSecrets()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var created = await fixture.Service.CreateSmbAsync(
            fixture.ProfileA, Smb(), new SmbCredentials("alice", SecretA), ct);

        var reopened = Fixture.CreateService(fixture.Temp.Database, fixture.Vault);
        var listed = await reopened.ListAsync(fixture.ProfileA, ct: ct);
        Assert.Equal(created.Id, Assert.Single(listed).Id);
        Assert.Equal(SecretA,
            (await reopened.ResolveSmbCredentialsAsync(fixture.ProfileA, created.Id, ct)).Password);
    }

    [Fact]
    public async Task CredentialStoreFailure_OnCreate_PersistsNothing()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Vault.FailWrites = true;

        var ex = await Assert.ThrowsAsync<CredentialStoreException>(() =>
            fixture.Service.CreateSmbAsync(
                fixture.ProfileA, Smb(), new SmbCredentials("alice", SecretA)));

        Assert.DoesNotContain(SecretA, ex.Message);
        Assert.Empty(await fixture.Service.ListAsync(fixture.ProfileA));
        Assert.DoesNotContain(SecretA, await fixture.RawMetaValuesAsync());
    }

    [Fact]
    public async Task CreateWithoutCredentials_ResolveReportsMissingSecret()
    {
        await using var fixture = await Fixture.CreateAsync();
        var created = await fixture.Service.CreateSmbAsync(fixture.ProfileA, Smb(), credentials: null);

        var ex = await Assert.ThrowsAsync<CredentialMissingException>(
            () => fixture.Service.ResolveSmbCredentialsAsync(fixture.ProfileA, created.Id));
        Assert.Equal(RemoteServerKind.Smb, ex.Kind);
        Assert.Equal(fixture.ProfileA, ex.ProfileId);
    }

    [Fact]
    public async Task EditWithWrongKind_IsRefused()
    {
        await using var fixture = await Fixture.CreateAsync();
        var created = await fixture.Service.CreateWebDavAsync(
            fixture.ProfileA, WebDavSource.Parse("https://dav.test/media"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Service.EditSmbAsync(fixture.ProfileA, created.Id, Smb()));
    }
}
