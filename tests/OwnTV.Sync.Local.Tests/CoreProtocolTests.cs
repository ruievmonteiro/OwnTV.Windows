using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using OwnTV.Backup.Own;
using OwnTV.Core.Ports;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local.Tests;

/// <summary>
/// Regression tests for the OwnTV_Core 1.0.72 companion contract: ports, session key, pairing
/// identity and the agreement gate on the signed auto listener.
/// </summary>
public sealed class CoreProtocolTests
{
    [Fact]
    public async Task CorePairRecordsCompanionPortAndReturnsRemoteIdentity()
    {
        using var peer = TestPeer.Create("phone", "Telemóvel");
        var pin = peer.Pairing.Begin();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        var client = new HttpPairingClient(http, SyncProtocol.CoreManualPort, SyncProtocolMode.Core);
        var hello = await client.HelloAsync(peer.Endpoint, pin, CancellationToken.None);
        var pair = await client.PairAsync(peer.Endpoint, pin, "pc", "PC OwnTV", CancellationToken.None);

        Assert.Equal("phone", hello.DeviceId);
        Assert.Equal("phone", pair.DeviceId);
        Assert.Equal("Telemóvel", pair.Name);

        var stored = await peer.State.GetPairedAsync("pc", CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Equal(SyncProtocol.CoreManualPort, stored.Port);
        Assert.Equal(pair.Secret, stored.Secret);
        Assert.Null(await peer.State.GetAgreementAsync("pc", CancellationToken.None));
    }

    [Fact]
    public async Task CoreManualFetchUsesHelloSessionAndPushUsesPairingSecret()
    {
        using var phone = TestPeer.Create("phone", "Telemóvel");
        var (secret, client) = await PairAsync(phone, phone.Pairing.Begin());
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        phone.Payloads.Seed(
            BackupSection.Favorites,
            new Fact("fav:remote", """{"from":"phone"}""", now, "phone", false));

        var hello = await client.HelloAsync(phone.Endpoint, secret, CancellationToken.None);
        Assert.Equal("phone", hello.DeviceId);
        Assert.False(string.IsNullOrWhiteSpace(hello.SessionPassword));

        var uri = HttpPairingClient.BuildUri(phone.Endpoint, SyncProtocol.CoreBackupDownloadPath);
        using var download = new HttpRequestMessage(HttpMethod.Get, uri);
        download.Headers.TryAddWithoutValidation(SyncProtocol.CredentialHeader, secret);
        using var downloaded = await http.SendAsync(download, CancellationToken.None);
        downloaded.EnsureSuccessStatusCode();

        var bytes = await downloaded.Content.ReadAsByteArrayAsync(CancellationToken.None);
        var codec = new OwnBackupPayloadCodec();
        await using (var container = new MemoryStream(bytes, writable: false))
        {
            var payload = await codec.ReadAsync(container, hello.SessionPassword, CancellationToken.None);
            Assert.Contains(
                payload.Sections[BackupSection.Favorites].Facts,
                fact => fact.EntityKey == "fav:remote");
        }

        // The pairing secret is a different key: Core deliberately never uses it for /backup.own.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            codec.ReadAsync(new MemoryStream(bytes, writable: false), secret, CancellationToken.None));

        await using var outgoing = new MemoryStream();
        await codec.WriteAsync(
            new BackupPayload(
                SyncProtocol.CorePayloadVersion,
                new Dictionary<BackupSection, SectionData>
                {
                    [BackupSection.History] = new(
                        BackupSection.History,
                        [new Fact("history:pc", """{"from":"pc"}""", now, "pc", false)])
                },
                new Dictionary<string, byte[]>()),
            outgoing,
            secret,
            CancellationToken.None);

        var dataUrl = "data:application/octet-stream;base64," + Convert.ToBase64String(outgoing.ToArray());
        using var upload = new HttpRequestMessage(
            HttpMethod.Post,
            HttpPairingClient.BuildUri(phone.Endpoint, SyncProtocol.CoreBackupUploadPath));
        upload.Headers.TryAddWithoutValidation(SyncProtocol.CredentialHeader, secret);
        upload.Content = new StringContent(dataUrl, Encoding.UTF8, "text/plain");
        using var uploaded = await http.SendAsync(upload, CancellationToken.None);
        uploaded.EnsureSuccessStatusCode();

        Assert.Contains(phone.Payloads.Snapshot(BackupSection.History), fact => fact.EntityKey == "history:pc");
    }

    [Fact]
    public async Task SignedAutoRoutesRefusePairingWithoutAgreement()
    {
        using var phone = TestPeer.Create("phone", "Telemóvel");
        var (secret, _) = await PairAsync(phone, phone.Pairing.Begin());
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var signer = new HmacRequestSigner();

        async Task<HttpResponseMessage> AutoHelloAsync()
        {
            var uri = HttpPairingClient.BuildUri(phone.Endpoint, SyncProtocol.CoreAutoHelloPath);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var time = signer.NowUnixMs;
            var nonce = Guid.NewGuid().ToString("N");
            request.Headers.TryAddWithoutValidation(SyncProtocol.CoreDeviceHeader, "pc");
            request.Headers.TryAddWithoutValidation(SyncProtocol.CoreTimeHeader, time.ToString(CultureInfo.InvariantCulture));
            request.Headers.TryAddWithoutValidation(SyncProtocol.CoreNonceHeader, nonce);
            request.Headers.TryAddWithoutValidation(
                SyncProtocol.CoreSignatureHeader,
                signer.SignCore(secret, "GET", SyncProtocol.CoreAutoHelloPath, time, nonce, []));
            return await http.SendAsync(request, CancellationToken.None);
        }

        using var refused = await AutoHelloAsync();
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("no-agreement", await refused.Content.ReadAsStringAsync(CancellationToken.None));

        using var ask = new HttpRequestMessage(
            HttpMethod.Post,
            HttpPairingClient.BuildUri(phone.Endpoint, SyncProtocol.CoreAutoSyncAskPath));
        ask.Headers.TryAddWithoutValidation(SyncProtocol.CredentialHeader, secret);
        ask.Content = new StringContent(
            """{"sections":["SOURCES","FAVORITES"],"profile":"Sala","timing":"TEN_MINUTES"}""",
            Encoding.UTF8,
            "application/json");
        using var asked = await http.SendAsync(ask, CancellationToken.None);
        asked.EnsureSuccessStatusCode();
        using var answer = JsonDocument.Parse(await asked.Content.ReadAsStringAsync(CancellationToken.None));
        Assert.True(answer.RootElement.GetProperty("accepted").GetBoolean());
        Assert.Equal(SyncProtocol.CoreAutoSyncPort, answer.RootElement.GetProperty("autoPort").GetInt32());
        Assert.Contains(
            answer.RootElement.GetProperty("sections").EnumerateArray().Select(item => item.GetString()),
            name => name == "SOURCES");

        using var accepted = await AutoHelloAsync();
        accepted.EnsureSuccessStatusCode();
        using var hello = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync(CancellationToken.None));
        var sections = hello.RootElement.GetProperty("sections").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Contains("SOURCES", sections);
        Assert.Contains("FAVORITES", sections);
        Assert.Equal(SyncProtocol.CoreAutoSyncPort, hello.RootElement.GetProperty("port").GetInt32());
    }

    [Fact]
    public async Task StalePairedPortIsMigratedToCoreCompanionPort()
    {
        using var peer = TestPeer.Create("phone", "Telemóvel", SyncProtocol.CoreManualPort);
        var (secret, _) = await PairAsync(peer, peer.Pairing.Begin());
        await peer.State.UpsertPairedAsync(
            new PairedDevice(
                "pc",
                "PC OwnTV",
                secret,
                "127.0.0.1",
                SyncProtocol.CoreAutoSyncPort,
                DateTimeOffset.UtcNow),
            CancellationToken.None);

        var coordinator = new SyncCoordinator(
            peer.Identity,
            peer.State,
            peer.Payloads,
            new MergeEngine(),
            new OwnBackupPayloadCodec(),
            new HmacRequestSigner(),
            SyncProtocol.CoreManualPort,
            60_000,
            protocol: SyncProtocolMode.Core);

        try
        {
            var report = await coordinator.RunOnceAsync(CancellationToken.None);
            Assert.True(report.Success, report.Error);
            var stored = await peer.State.GetPairedAsync("pc", CancellationToken.None);
            Assert.NotNull(stored);
            Assert.Equal(SyncProtocol.CoreManualPort, stored.Port);
        }
        finally
        {
            await coordinator.DisposeAsync();
        }
    }

    private static async Task<(string Secret, HttpPairingClient Client)> PairAsync(TestPeer peer, string pin)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var client = new HttpPairingClient(http, SyncProtocol.CoreManualPort, SyncProtocolMode.Core);
        var pair = await client.PairAsync(peer.Endpoint, pin, "pc", "PC OwnTV", CancellationToken.None);
        return (pair.Secret, client);
    }
}
