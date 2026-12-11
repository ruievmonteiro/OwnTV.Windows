using System.Globalization;
using System.Net;
using Microsoft.Data.Sqlite;
using OwnTV.Backup.Own;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;
using OwnTV.Sync.Local;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Wave 6 pre-merge verification evidence: real mid-transaction rollback (trigger-injected
/// failure after a first write) for grouped settings writes; wire compatibility of BOTH sync
/// contracts against the Mobile stores (pairing, HMAC validation order — bad signature does not
/// burn the nonce — Core query-string canonicalization, time window); nonce concurrency; and
/// partial-failure reconvergence between two Mobile payload stores.
/// </summary>
public sealed class MobileSyncWireVerificationTests
{
    [Fact]
    public async Task Rollback_PlaylistCleanup_SecondKeyFailure_RollsBackFirstKey()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var store = new MobilePlaylistPreferences(temp.Database);
        var ct = CancellationToken.None;

        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var trigger = connection.Command("""
                CREATE TRIGGER wave6_probe_playlist
                BEFORE INSERT ON windows_meta
                WHEN NEW.`key` = 'playlist.nameStrip.7'
                BEGIN SELECT RAISE(ABORT, 'probe'); END;
                """);
            await trigger.ExecuteNonQueryAsync(ct);
        }

        try
        {
            await Assert.ThrowsAsync<SqliteException>(() =>
                store.SetNameCleanupAsync(7, new ChannelNameCleanupSettings(true, "X"), ct));
        }
        finally
        {
            await using var connection = await temp.Database.OpenAsync();
            await using var drop = connection.Command("DROP TRIGGER IF EXISTS wave6_probe_playlist;");
            await drop.ExecuteNonQueryAsync(ct);
        }

        var cleanup = await store.GetNameCleanupAsync(7, ct);
        Assert.False(cleanup.Enabled);
        Assert.Null(cleanup.Strip);
        await using var verify = await temp.Database.OpenAsync();
        Assert.Equal(0L, await ScalarAsync(verify,
            "SELECT COUNT(*) FROM windows_meta WHERE `key` LIKE 'playlist.%' AND `key` LIKE '%.7'"));
    }

    [Fact]
    public async Task Rollback_SourceConnectionTest_ThirdKeyFailure_RollsBackAllKeys()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var store = new MobileSourceConnectionTestStore(temp.Database);
        var ct = CancellationToken.None;

        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var trigger = connection.Command("""
                CREATE TRIGGER wave6_probe_conntest
                BEFORE INSERT ON windows_meta
                WHEN NEW.`key` = 'source.connection.atLeast.7'
                BEGIN SELECT RAISE(ABORT, 'probe'); END;
                """);
            await trigger.ExecuteNonQueryAsync(ct);
        }

        try
        {
            await Assert.ThrowsAsync<SqliteException>(() =>
                store.SaveAsync(7, new ConnectionLimitInfo(3, DateTimeOffset.UtcNow, AtLeast: true, Ignore: false), ct));
        }
        finally
        {
            await using var connection = await temp.Database.OpenAsync();
            await using var drop = connection.Command("DROP TRIGGER IF EXISTS wave6_probe_conntest;");
            await drop.ExecuteNonQueryAsync(ct);
        }

        Assert.Equal(new ConnectionLimitInfo(), await store.LoadAsync(7, ct));
        await using var verify = await temp.Database.OpenAsync();
        Assert.Equal(0L, await ScalarAsync(verify,
            "SELECT COUNT(*) FROM windows_meta WHERE `key` LIKE 'source.connection.%.7'"));
    }

    [Fact]
    public async Task Wire_LegacyPairSignedExportImport_WithMobileStores()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        using var peer = await MobilePeer.CreateAsync(temp.Database, "phone", "Telemóvel");
        var pin = peer.Pairing.Begin();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        var pairing = new HttpPairingClient(http, myPort: 9100, mode: SyncProtocolMode.Legacy);
        var hello = await pairing.HelloAsync(peer.Endpoint, string.Empty, CancellationToken.None);
        Assert.Equal(peer.Identity.DeviceId, hello.DeviceId);
        var pair = await pairing.PairAsync(peer.Endpoint, pin, "phone", "Telemóvel", CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(pair.Secret));

        // Pairing landed in the Mobile sync tables.
        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(1L, await ScalarAsync(connection,
                "SELECT COUNT(*) FROM windows_sync_devices WHERE deviceId = 'phone'"));
        }

        var signer = new HmacRequestSigner();
        var transport = new HttpAutoSyncTransport("phone", signer, http: http, mode: SyncProtocolMode.Legacy);
        var capabilities = await transport.NegotiateAsync(
            peer.Endpoint, pair.Secret,
            new ProtocolCapabilities(SyncProtocol.Version, Enum.GetValues<BackupSection>().ToHashSet(), 9100, 60_000),
            CancellationToken.None);
        Assert.Equal(SyncProtocol.Version, capabilities.Version);

        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await peer.Payloads.ApplyAsync(new BackupPayload(
            1,
            new Dictionary<BackupSection, SectionData>
            {
                [BackupSection.Favorites] = new(BackupSection.Favorites,
                    [new Fact("fav:1", """{"on":true}""", stamp, "phone", false)]),
            },
            new Dictionary<string, byte[]>()), CancellationToken.None);

        var exported = await transport.ExportAsync(peer.Endpoint, pair.Secret, CancellationToken.None);
        Assert.Equal(1, exported.SchemaVersion);
        exported.Content.Position = 0;
        var decoded = await new OwnBackupPayloadCodec().ReadAsync(exported.Content, password: null, CancellationToken.None);
        Assert.Equal("fav:1", Assert.Single(decoded.Sections[BackupSection.Favorites].Facts).EntityKey);

        exported.Content.Position = 0;
        await transport.ImportAsync(peer.Endpoint, pair.Secret, exported, CancellationToken.None);
    }

    [Fact]
    public async Task Wire_BadSignatureDoesNotBurnNonce_GoodSignatureThenReplayRejected()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        using var peer = await MobilePeer.CreateAsync(temp.Database, "phone", "Telemóvel");
        var ct = CancellationToken.None;
        await peer.State.UpsertPairedAsync(
            new PairedDevice("pc", "PC OwnTV", "shared-secret", "127.0.0.1", 9100, DateTimeOffset.UtcNow), ct);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var signer = new HmacRequestSigner();
        var uri = HttpPairingClient.BuildUri(peer.Endpoint, SyncProtocol.ExportPath);
        var time = signer.NowUnixMs;
        const string nonce = "fixed-nonce-order-test";

        HttpRequestMessage Build(string signature) =>
            BuildRequest(uri, "pc", time.ToString(CultureInfo.InvariantCulture), nonce, signature);

        // 1) Bad signature: rejected BEFORE nonce consumption.
        var badSignature = signer.Sign("wrong-secret", "GET", SyncProtocol.ExportPath, time, nonce, []);
        using (var bad = Build(badSignature))
        using (var badResponse = await http.SendAsync(bad, ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, badResponse.StatusCode);
        }

        // 2) Good signature with the SAME nonce: accepted (nonce was not burned by the bad attempt).
        var goodSignature = signer.Sign("shared-secret", "GET", SyncProtocol.ExportPath, time, nonce, []);
        using (var good = Build(goodSignature))
        using (var goodResponse = await http.SendAsync(good, ct))
        {
            Assert.Equal(HttpStatusCode.OK, goodResponse.StatusCode);
        }

        // 3) Replay of the good request: nonce now consumed.
        using (var replay = Build(goodSignature))
        using (var replayResponse = await http.SendAsync(replay, ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, replayResponse.StatusCode);
        }

        HttpRequestMessage BuildRequest(string requestUri, string device, string at, string n, string signature)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            request.Headers.TryAddWithoutValidation(SyncProtocol.DeviceHeader, device);
            request.Headers.TryAddWithoutValidation(SyncProtocol.TimeHeader, at);
            request.Headers.TryAddWithoutValidation(SyncProtocol.NonceHeader, n);
            request.Headers.TryAddWithoutValidation(SyncProtocol.SignatureHeader, signature);
            return request;
        }
    }

    [Fact]
    public async Task Wire_CoreCanonicalizationIgnoresQuery_AndTimeWindowEnforced()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        using var peer = await MobilePeer.CreateAsync(temp.Database, "phone", "Telemóvel");
        var ct = CancellationToken.None;
        await peer.State.UpsertPairedAsync(
            new PairedDevice("pc", "PC OwnTV", "core-secret", "127.0.0.1", 8089, DateTimeOffset.UtcNow), ct);
        await peer.State.UpsertAgreementAsync(
            new AutoSyncAgreement("pc", new HashSet<string> { "FAVORITES" }, 1, "PC OwnTV", 60_000, 0, 0, 0), ct);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var signer = new HmacRequestSigner();

        async Task<HttpResponseMessage> AutoHelloAsync(string uri, long time, string nonce)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var signature = signer.SignCore("core-secret", "GET", SyncProtocol.CoreAutoHelloPath, time, nonce, []);
            request.Headers.TryAddWithoutValidation(SyncProtocol.CoreDeviceHeader, "pc");
            request.Headers.TryAddWithoutValidation(SyncProtocol.CoreTimeHeader, time.ToString(CultureInfo.InvariantCulture));
            request.Headers.TryAddWithoutValidation(SyncProtocol.CoreNonceHeader, nonce);
            request.Headers.TryAddWithoutValidation(SyncProtocol.CoreSignatureHeader, signature);
            return await http.SendAsync(request, ct);
        }

        // Query string present in the URI but absent from the canonical signature: accepted.
        var uriWithQuery = HttpPairingClient.BuildUri(peer.Endpoint, SyncProtocol.CoreAutoHelloPath) + "?probe=1";
        using (var accepted = await AutoHelloAsync(uriWithQuery, signer.NowUnixMs, Guid.NewGuid().ToString("N")))
        {
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }

        // Correctly signed but 6 minutes old: outside the ±5 minute window.
        var staleTime = signer.NowUnixMs - (6 * 60 * 1000L);
        using (var stale = await AutoHelloAsync(
            HttpPairingClient.BuildUri(peer.Endpoint, SyncProtocol.CoreAutoHelloPath),
            staleTime, Guid.NewGuid().ToString("N")))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        }
    }

    [Fact]
    public async Task Wire_CoreBadSignatureDoesNotBurnNonce_GoodSameNonceSucceeds_ThenReplayRejected()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        using var peer = await MobilePeer.CreateAsync(temp.Database, "phone", "Telemóvel");
        var ct = CancellationToken.None;
        await peer.State.UpsertPairedAsync(
            new PairedDevice("pc", "PC OwnTV", "core-secret", "127.0.0.1", 8089, DateTimeOffset.UtcNow), ct);
        await peer.State.UpsertAgreementAsync(
            new AutoSyncAgreement("pc", new HashSet<string> { "FAVORITES" }, 1, "PC OwnTV", 60_000, 0, 0, 0), ct);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var signer = new HmacRequestSigner();
        var uri = HttpPairingClient.BuildUri(peer.Endpoint, SyncProtocol.CoreAutoHelloPath);
        var time = signer.NowUnixMs;
        const string nonce = "core-nonce-order-test";

        HttpRequestMessage Build(string signature)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation(SyncProtocol.CoreDeviceHeader, "pc");
            request.Headers.TryAddWithoutValidation(SyncProtocol.CoreTimeHeader, time.ToString(CultureInfo.InvariantCulture));
            request.Headers.TryAddWithoutValidation(SyncProtocol.CoreNonceHeader, nonce);
            request.Headers.TryAddWithoutValidation(SyncProtocol.CoreSignatureHeader, signature);
            return request;
        }

        // 1) Bad signature on the Core handler: rejected BEFORE nonce consumption.
        var badSignature = signer.SignCore("wrong-secret", "GET", SyncProtocol.CoreAutoHelloPath, time, nonce, []);
        using (var bad = Build(badSignature))
        using (var badResponse = await http.SendAsync(bad, ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, badResponse.StatusCode);
        }

        // 2) Good signature with the SAME nonce: accepted.
        var goodSignature = signer.SignCore("core-secret", "GET", SyncProtocol.CoreAutoHelloPath, time, nonce, []);
        using (var good = Build(goodSignature))
        using (var goodResponse = await http.SendAsync(good, ct))
        {
            Assert.Equal(HttpStatusCode.OK, goodResponse.StatusCode);
        }

        // 3) Replay: nonce consumed by the good request.
        using (var replay = Build(goodSignature))
        using (var replayResponse = await http.SendAsync(replay, ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, replayResponse.StatusCode);
        }
    }

    [Fact]
    public async Task NonceConcurrency_ExactlyOneOfParallelAttemptsWins()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var state = new MobileSyncStateStore(temp.Database);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => state.TryRememberNonceAsync("race-nonce", now, CancellationToken.None))));

        Assert.Equal(1, results.Count(ok => ok));
    }

    [Fact]
    public async Task PartialFailure_Reconvergence_LocalApplySurvivesPeerFailure_ThenRetryConverges()
    {
        using var tempA = await TempMobileDatabase.CreateAsync();
        using var tempB = await TempMobileDatabase.CreateAsync();
        var storeA = new MobileSyncPayloadStore(tempA.Database);
        var storeB = new MobileSyncPayloadStore(tempB.Database);
        var ct = CancellationToken.None;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        BackupPayload Payload(string key, string json, string device) => new(
            1,
            new Dictionary<BackupSection, SectionData>
            {
                [BackupSection.Favorites] = new(BackupSection.Favorites, [new Fact(key, json, now, device, false)]),
            },
            new Dictionary<string, byte[]>(StringComparer.Ordinal));

        await storeA.ApplyAsync(Payload("fav:a", """{"from":"a"}""", "dev-a"), ct);
        await storeB.ApplyAsync(Payload("fav:b", """{"from":"b"}""", "dev-b"), ct);

        var merge = new MergeEngine().Merge(new MergeInput(
            await storeA.ExportAsync(ct), await storeB.ExportAsync(ct),
            Enum.GetValues<BackupSection>().ToHashSet(), now));
        var merged = merge.ToPayload(1);

        // Local apply succeeds; peer import fails (cancelled) — peer unchanged, local converged.
        await storeA.ApplyAsync(merged, ct);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storeB.ApplyAsync(merged, cts.Token));
        Assert.Equal(["fav:b"],
            (await storeB.ExportAsync(ct)).Sections[BackupSection.Favorites].Facts.Select(f => f.EntityKey).ToArray());
        Assert.Equal(2, (await storeA.ExportAsync(ct)).Sections[BackupSection.Favorites].Facts.Count);

        // Retry converges both stores to the same fact set.
        await storeB.ApplyAsync(merged, ct);
        var keysA = (await storeA.ExportAsync(ct)).Sections[BackupSection.Favorites].Facts
            .Select(f => f.EntityKey).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        var keysB = (await storeB.ExportAsync(ct)).Sections[BackupSection.Favorites].Facts
            .Select(f => f.EntityKey).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(["fav:a", "fav:b"], keysA);
        Assert.Equal(keysA, keysB);
    }

    private sealed record MobilePeer(
        MobileDeviceIdentity Identity,
        MobileSyncStateStore State,
        MobileSyncPayloadStore Payloads,
        PairingState Pairing,
        SyncEndpointHandler Handler,
        LocalSyncServer Server) : IDisposable
    {
        public static async Task<MobilePeer> CreateAsync(MobileDatabase database, string deviceId, string name)
        {
            var identity = await MobileDeviceIdentity.CreateAsync(database, name).ConfigureAwait(false);
            _ = deviceId; // identity comes from the persisted GUID; deviceId kept for call-site clarity
            var state = new MobileSyncStateStore(database);
            var payloads = new MobileSyncPayloadStore(database);
            var pairing = new PairingState();
            var handler = new SyncEndpointHandler(
                identity, state, payloads, new OwnBackupPayloadCodec(), new HmacRequestSigner(), pairing);
            var server = new LocalSyncServer(handler, 0, IPAddress.Loopback);
            server.Start();
            return new MobilePeer(identity, state, payloads, pairing, handler, server);
        }

        public DeviceEndpoint Endpoint => new("127.0.0.1", Server.Port, Identity.DeviceId);

        public void Dispose() => Server.DisposeAsync().GetAwaiter().GetResult();
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0, CultureInfo.InvariantCulture);
    }
}
