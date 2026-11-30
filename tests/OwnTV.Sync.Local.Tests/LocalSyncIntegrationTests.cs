using System.Net;
using OwnTV.Backup.Own;
using OwnTV.Core.Ports;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local.Tests;

public sealed class LocalSyncIntegrationTests
{
    [Fact]
    public async Task PairingThenSignedRequestsExchangePayloads()
    {
        using var peer = TestPeer.Create("pc", "PC OwnTV");
        var pin = peer.Pairing.Begin();
        Assert.False(string.IsNullOrWhiteSpace(pin));

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var pairing = new HttpPairingClient(http, myPort: 9100, mode: SyncProtocolMode.Legacy);
        var hello = await pairing.HelloAsync(peer.Endpoint, string.Empty, CancellationToken.None);
        Assert.Equal("pc", hello.DeviceId);
        Assert.False(string.IsNullOrWhiteSpace(hello.SessionPassword));

        var pair = await pairing.PairAsync(peer.Endpoint, pin, "phone", "Telemóvel", CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(pair.Secret));

        var stored = await peer.State.GetPairedAsync("phone", CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Equal(pair.Secret, stored.Secret);
        Assert.Equal(9100, stored.Port);
        Assert.Equal("127.0.0.1", stored.Address);
        Assert.False(peer.Pairing.IsActive);

        var signer = new HmacRequestSigner();
        var transport = new HttpAutoSyncTransport("phone", signer, http: http, mode: SyncProtocolMode.Legacy);
        var capabilities = await transport.NegotiateAsync(
            peer.Endpoint,
            pair.Secret,
            new ProtocolCapabilities(
                SyncProtocol.Version,
                Enum.GetValues<BackupSection>().ToHashSet(),
                9100,
                60_000),
            CancellationToken.None);

        Assert.Equal(SyncProtocol.Version, capabilities.Version);
        Assert.Equal(peer.Server.Port, capabilities.AutoSyncPort);

        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await peer.Payloads.ApplyAsync(
            new BackupPayload(
                1,
                new Dictionary<BackupSection, SectionData>
                {
                    [BackupSection.Favorites] = new(
                        BackupSection.Favorites,
                        [new Fact("fav:1", """{"on":true}""", stamp, "pc", false)])
                },
                new Dictionary<string, byte[]>()),
            CancellationToken.None);

        var exported = await transport.ExportAsync(peer.Endpoint, pair.Secret, CancellationToken.None);
        Assert.Equal(1, exported.SchemaVersion);

        exported.Content.Position = 0;
        var decoded = await new OwnBackupPayloadCodec()
            .ReadAsync(exported.Content, password: null, CancellationToken.None);

        var fact = Assert.Single(decoded.Sections[BackupSection.Favorites].Facts);
        Assert.Equal("fav:1", fact.EntityKey);

        exported.Content.Position = 0;
        await transport.ImportAsync(peer.Endpoint, pair.Secret, exported, CancellationToken.None);
    }

    [Fact]
    public async Task ReplayedNonceIsRejected()
    {
        using var peer = TestPeer.Create("pc", "PC OwnTV");
        var pin = peer.Pairing.Begin();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        var pair = await new HttpPairingClient(http, 9100, mode: SyncProtocolMode.Legacy)
            .PairAsync(peer.Endpoint, pin, "phone", "Telemóvel", CancellationToken.None);

        var signer = new HmacRequestSigner();
        const string nonce = "fixed-nonce-for-replay-test";
        var time = signer.NowUnixMs;
        var signature = signer.Sign(pair.Secret, "GET", SyncProtocol.ExportPath, time, nonce, []);

        static HttpRequestMessage Build(string uri, string device, string time, string nonce, string signature)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation(SyncProtocol.DeviceHeader, device);
            request.Headers.TryAddWithoutValidation(SyncProtocol.TimeHeader, time);
            request.Headers.TryAddWithoutValidation(SyncProtocol.NonceHeader, nonce);
            request.Headers.TryAddWithoutValidation(SyncProtocol.SignatureHeader, signature);
            return request;
        }

        var uri = HttpPairingClient.BuildUri(peer.Endpoint, SyncProtocol.ExportPath);
        using var first = Build(uri, "phone", time.ToString(System.Globalization.CultureInfo.InvariantCulture), nonce, signature);
        using var firstResponse = await http.SendAsync(first, CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);

        using var second = Build(uri, "phone", time.ToString(System.Globalization.CultureInfo.InvariantCulture), nonce, signature);
        using var secondResponse = await http.SendAsync(second, CancellationToken.None);
        Assert.Equal(HttpStatusCode.Unauthorized, secondResponse.StatusCode);
    }

    [Fact]
    public async Task CoordinatorConvergesBothPayloadStores()
    {
        using var pc = TestPeer.Create("pc", "PC OwnTV");
        using var phone = TestPeer.Create("phone", "Telemóvel");

        var pin = phone.Pairing.Begin();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var pair = await new HttpPairingClient(http, pc.Server.Port, mode: SyncProtocolMode.Legacy)
            .PairAsync(phone.Endpoint, pin, "pc", "PC OwnTV", CancellationToken.None);

        await pc.State.UpsertPairedAsync(
            new PairedDevice(
                "phone",
                "Telemóvel",
                pair.Secret,
                "127.0.0.1",
                phone.Server.Port,
                DateTimeOffset.UtcNow),
            CancellationToken.None);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        pc.Payloads.Seed(BackupSection.Favorites, new Fact("fav:pc", """{"from":"pc"}""", now - 1_000, "pc", false));
        phone.Payloads.Seed(BackupSection.Favorites, new Fact("fav:phone", """{"from":"phone"}""", now - 2_000, "phone", false));

        var coordinator = new SyncCoordinator(
            pc.Identity,
            pc.State,
            pc.Payloads,
            new MergeEngine(),
            new OwnBackupPayloadCodec(),
            new HmacRequestSigner(),
            pc.Server.Port,
            60_000,
            protocol: SyncProtocolMode.Legacy);

        try
        {
            var report = await coordinator.RunOnceAsync(CancellationToken.None);

            Assert.True(report.Success, report.Error);
            Assert.Equal(2, report.AppliedChanges);
            Assert.Contains(pc.Payloads.Snapshot(BackupSection.Favorites), fact => fact.EntityKey == "fav:phone");
            Assert.Contains(phone.Payloads.Snapshot(BackupSection.Favorites), fact => fact.EntityKey == "fav:pc");
        }
        finally
        {
            await coordinator.DisposeAsync();
        }
    }

    [Fact]
    public async Task CoreProtocolConvergesBothPayloadStores()
    {
        using var pc = TestPeer.Create("pc", "PC OwnTV");
        using var phone = TestPeer.Create("phone", "Telemóvel");

        var pin = phone.Pairing.Begin();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var pairing = new HttpPairingClient(http, pc.Server.Port, mode: SyncProtocolMode.Core);
        var hello = await pairing.HelloAsync(phone.Endpoint, pin, CancellationToken.None);
        Assert.Equal(21, hello.PayloadVersion);

        var pair = await pairing.PairAsync(phone.Endpoint, pin, "pc", "PC OwnTV", CancellationToken.None);
        Assert.Equal("phone", pair.DeviceId);
        await pc.State.UpsertPairedAsync(
            new PairedDevice("phone", "Telemóvel", pair.Secret, "127.0.0.1", phone.Server.Port, DateTimeOffset.UtcNow),
            CancellationToken.None);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        pc.Payloads.Seed(BackupSection.Favorites, new Fact("fav:pc", """{"from":"pc"}""", now - 1_000, "pc", false));
        phone.Payloads.Seed(BackupSection.Favorites, new Fact("fav:phone", """{"from":"phone"}""", now - 2_000, "phone", false));

        var coordinator = new SyncCoordinator(
            pc.Identity,
            pc.State,
            pc.Payloads,
            new MergeEngine(),
            new OwnBackupPayloadCodec(),
            new HmacRequestSigner(),
            pc.Server.Port,
            60_000,
            protocol: SyncProtocolMode.Core);

        try
        {
            var report = await coordinator.RunOnceAsync(CancellationToken.None);
            Assert.True(report.Success, report.Error);
            Assert.Equal(2, report.AppliedChanges);
            Assert.Contains(pc.Payloads.Snapshot(BackupSection.Favorites), fact => fact.EntityKey == "fav:phone");
            Assert.Contains(phone.Payloads.Snapshot(BackupSection.Favorites), fact => fact.EntityKey == "fav:pc");
        }
        finally
        {
            await coordinator.DisposeAsync();
        }
    }
}
