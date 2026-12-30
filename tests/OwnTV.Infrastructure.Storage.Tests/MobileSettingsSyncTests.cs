using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Wave 6 settings/sync persistence: legacy-exact formats/defaults/validation on `windows_meta`,
/// atomic grouped writes, concurrent general/network edits without lost updates, clean-slate
/// device identity, pairing/agreement/nonce lifecycles, fact conflict rules, and v6→v7 migration
/// over a populated database.
/// </summary>
public sealed class MobileSettingsSyncTests
{
    [Fact]
    public async Task Language_AndUi_AndOverlay_PreserveLegacySemantics()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = CancellationToken.None;

        var language = new MobileLanguageSettingsStore(temp.Database);
        Assert.Equal("en-US", (await language.LoadAsync(ct)).Culture);
        await language.SaveAsync(new LanguageSettings("pt-PT"), ct);
        Assert.Equal("pt-PT", (await language.LoadAsync(ct)).Culture);
        await language.SaveAsync(new LanguageSettings("  "), ct); // whitespace passes verbatim (legacy)
        Assert.Equal("  ", (await language.LoadAsync(ct)).Culture);
        await language.SaveAsync(new LanguageSettings(""), ct);
        Assert.Equal("en-US", (await language.LoadAsync(ct)).Culture); // empty falls back

        var ui = new MobileUiSettings(temp.Database);
        Assert.Equal(UiPreferences.Default, await ui.LoadAsync(ct));
        await ui.SaveAsync(new UiPreferences(120, false), ct);
        Assert.Equal(new UiPreferences(120, false), await ui.LoadAsync(ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ui.SaveAsync(new UiPreferences(200, true), ct));
        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var clamp = connection.Command("""
                UPDATE windows_meta SET `value` = '9999' WHERE `key` = 'ui.scalePercent';
                """);
            await clamp.ExecuteNonQueryAsync(ct);
        }
        Assert.Equal(150, (await ui.LoadAsync(ct)).ScalePercent); // load clamps

        var overlay = new MobileOverlaySettings(temp.Database);
        Assert.Equal(OverlayPreferences.Default, await overlay.LoadAsync(ct));
        await overlay.SaveAsync(new OverlayPreferences(false, 24), ct);
        Assert.Equal(new OverlayPreferences(false, 24), await overlay.LoadAsync(ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            overlay.SaveAsync(new OverlayPreferences(true, 10), ct));
    }

    [Fact]
    public async Task General_CorruptJsonThrows_RoundTripOverridesOnly_NetworkConcurrentEditsNoLostUpdates()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var general = new MobileGeneralSettingsStore(temp.Database);
        var network = new MobileNetworkSettingsStore(general);
        var ct = CancellationToken.None;

        var defaults = await general.LoadAsync(ct);
        Assert.Equal("dark", defaults.Get("theme"));
        Assert.Equal("", defaults.Get("backup.last_path"));

        await general.UpdateAsync(current => current.With("volume", 42), ct);
        var saved = await general.LoadAsync(ct);
        Assert.Equal(42, saved.GetInt("volume"));
        await using (var connection = await temp.Database.OpenAsync())
        {
            var document = await ScalarStringAsync(connection,
                "SELECT `value` FROM windows_meta WHERE `key` = 'general.values'");
            Assert.NotNull(document);
            Assert.Contains("\"volume\":\"42\"", document);
            Assert.DoesNotContain("\"theme\"", document); // defaults are never persisted
        }

        // Concurrent general + proxy + dns edits: all must survive.
        await Task.WhenAll(
            general.UpdateAsync(c => c.With("accent", "gold"), ct),
            network.SaveProxyAsync(new ProxyConfig(true, "  proxy.local ", 70000, "u", "p"), ct),
            network.SaveDnsAsync(new DnsConfig(true, " dns.local ", 0, " https://doh "), ct));

        var merged = await general.LoadAsync(ct);
        Assert.Equal("gold", merged.Get("accent"));
        Assert.Equal(42, merged.GetInt("volume"));
        var proxy = await network.LoadProxyAsync(ct);
        Assert.True(proxy.Enabled);
        Assert.Equal("proxy.local", proxy.Host); // trimmed
        Assert.Equal(65535, proxy.Port);         // clamped
        Assert.Equal("u", proxy.Username);       // untrimmed fields preserved
        var dns = await network.LoadDnsAsync(ct);
        Assert.Equal("dns.local", dns.Host);
        Assert.Equal(1, dns.Port);               // clamp(0, 1, 65535) = 1 (legacy floor)
        Assert.Equal("https://doh", dns.DohUrl);

        // Corrupt JSON still throws (legacy behavior preserved, no silent fallback).
        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var corrupt = connection.Command("""
                UPDATE windows_meta SET `value` = '{broken' WHERE `key` = 'general.values';
                """);
            await corrupt.ExecuteNonQueryAsync(ct);
        }

        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => general.LoadAsync(ct));
    }

    [Fact]
    public async Task PlaylistPreferences_RoundTrip_LegacyAliases_GroupedAtomicity_RemoveSource()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var store = new MobilePlaylistPreferences(temp.Database);
        var ct = CancellationToken.None;

        var initial = await store.LoadAsync(ct);
        Assert.Equal(-1, initial.DefaultSourceId);
        Assert.Equal(PlaylistRefresh.Off, initial.RefreshFor(5));

        await store.SetDefaultSourceAsync(5, ct);
        await store.SetRefreshAsync(5, new PlaylistRefresh(PlaylistRefreshMode.Manual, 3), ct);
        await store.SetNameCleanupAsync(5, new ChannelNameCleanupSettings(true, "  HD  "), ct);
        var loaded = await store.LoadAsync(ct);
        Assert.Equal(5, loaded.DefaultSourceId);
        Assert.Equal(PlaylistRefreshMode.Manual, loaded.RefreshFor(5).Mode);
        Assert.Equal(3, loaded.RefreshFor(5).ManualDays);
        var cleanup = await store.GetNameCleanupAsync(5, ct);
        Assert.True(cleanup.Enabled);
        Assert.Equal("HD", cleanup.Strip);

        // Legacy serialized alias still parses.
        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var alias = connection.Command("""
                UPDATE windows_meta SET `value` = 'HOURS_24' WHERE `key` = 'playlist.refresh.5';
                """);
            await alias.ExecuteNonQueryAsync(ct);
        }

        Assert.Equal(new PlaylistRefresh(PlaylistRefreshMode.Manual, 1), (await store.LoadAsync(ct)).RefreshFor(5));

        // Grouped cleanup write is atomic: a cancelled operation writes neither key.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.SetNameCleanupAsync(7, new ChannelNameCleanupSettings(true, "X"), cts.Token));
        var rolledBack = await store.GetNameCleanupAsync(7, ct);
        Assert.False(rolledBack.Enabled);
        Assert.Null(rolledBack.Strip);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SetDefaultSourceAsync(-2, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.SetRefreshAsync(0, PlaylistRefresh.Off, ct));

        await store.RemoveSourceAsync(5, ct);
        Assert.Equal(-1, (await store.LoadAsync(ct)).DefaultSourceId);
    }

    [Fact]
    public async Task UpdateSettings_AndSourceConnectionTest_PreserveFormats_AndGroupedRollback()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = CancellationToken.None;

        var updates = new MobileUpdateSettings(temp.Database);
        Assert.Equal(UpdateSettings.Default, await updates.LoadAsync(ct));
        await updates.SaveAsync(new UpdateSettings(false, 12345, "1.2.3"), ct);
        Assert.Equal(new UpdateSettings(false, 12345, "1.2.3"), await updates.LoadAsync(ct));
        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal("0", await ScalarStringAsync(connection,
                "SELECT `value` FROM windows_meta WHERE `key` = 'update.autoCheckEnabled'"));
        }

        var connections = new MobileSourceConnectionTestStore(temp.Database);
        Assert.Equal(new ConnectionLimitInfo(), await connections.LoadAsync(9, ct));
        var probed = new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);
        await connections.SaveAsync(9, new ConnectionLimitInfo(-3, probed, AtLeast: true, Ignore: true), ct);
        Assert.Equal(new ConnectionLimitInfo(-3, probed, true, true), await connections.LoadAsync(9, ct));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            connections.SaveAsync(10, new ConnectionLimitInfo(5, probed, false, false), cts.Token));
        Assert.Equal(new ConnectionLimitInfo(), await connections.LoadAsync(10, ct)); // nothing written

        await connections.RemoveSourceAsync(9, ct);
        Assert.Equal(new ConnectionLimitInfo(), await connections.LoadAsync(9, ct));
    }

    [Fact]
    public async Task DeviceIdentity_NewGuidStableAcrossRestart_AndNamePersisted()
    {
        var directory = Path.Combine(Path.GetTempPath(), "owntv-tests");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}-wave6id.db");
        try
        {
            string firstId;
            {
                var database = new MobileDatabase(path);
                await database.MigrateAsync();
                var identity = await MobileDeviceIdentity.CreateAsync(database, "Living Room PC");
                firstId = identity.DeviceId;
                Assert.Equal(32, firstId.Length);
                Assert.All(firstId, c => Assert.True(Uri.IsHexDigit(c) && !char.IsUpper(c)));
                Assert.Equal("Living Room PC", identity.Name);
            }

            SqliteConnection.ClearAllPools();
            var reopened = new MobileDatabase(path);
            await reopened.MigrateAsync();
            var again = await MobileDeviceIdentity.CreateAsync(reopened);
            Assert.Equal(firstId, again.DeviceId);
            Assert.Equal("Living Room PC", again.Name);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch (IOException) { }
            }
        }
    }

    [Fact]
    public async Task SyncSettings_DefaultsRoundTrip_ValidationAndSectionFallback()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var store = new MobileSyncSettings(temp.Database);
        var ct = CancellationToken.None;

        Assert.Equal(SyncPreferences.Default, await store.LoadAsync(ct));

        var custom = new SyncPreferences(true, 9999, 1000, new HashSet<BackupSection> { BackupSection.Favorites, BackupSection.Settings }, SyncProtocolMode.Legacy);
        await store.SaveAsync(custom, ct);
        var loaded = await store.LoadAsync(ct);
        Assert.True(loaded.AutoSyncEnabled);
        Assert.Equal(9999, loaded.Port);
        Assert.Equal(15_000, loaded.GapMs); // floor applied on save
        Assert.Equal(SyncProtocolMode.Legacy, loaded.Protocol);
        Assert.Equal(2, loaded.Sections.Count);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.SaveAsync(custom with { Port = 0 }, ct));

        await using var connection = await temp.Database.OpenAsync();
        await using var corrupt = connection.Command("""
            UPDATE windows_meta SET `value` = 'Bogus,Nope' WHERE `key` = 'sync.sections';
            """);
        await corrupt.ExecuteNonQueryAsync(ct);
        Assert.Equal(SyncPreferences.Default.Sections, (await store.LoadAsync(ct)).Sections); // fallback to defaults
    }

    [Fact]
    public async Task SyncState_PairedAgreementsCascade_DueJoin_NonceReplayAndPrune()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var state = new MobileSyncStateStore(temp.Database);
        var ct = CancellationToken.None;
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

        await state.UpsertPairedAsync(new PairedDevice("dev-b", "Beta", "secret-b", "192.168.1.2", 8089, now), ct);
        await state.UpsertPairedAsync(new PairedDevice("dev-a", "Alpha", "secret-a", "192.168.1.3", 8710, now), ct);
        Assert.Equal(["Alpha", "Beta"], (await state.ListPairedAsync(ct)).Select(d => d.Name).ToArray());
        Assert.Equal("secret-a", (await state.GetPairedAsync("dev-a", ct))!.Secret);

        var agreement = new AutoSyncAgreement("dev-a", new HashSet<string> { "Favorites", "History" }, 1, "Alpha", 60_000, 0, 0, 0);
        await state.UpsertAgreementAsync(agreement, ct);
        Assert.Equal(agreement.Sections, (await state.GetAgreementAsync("dev-a", ct))!.Sections);
        Assert.Single(await state.ListDueAgreementsAsync(now.ToUnixTimeMilliseconds(), ct));

        // Agreement without a paired device cannot exist (FK), and deleting the device cascades.
        await Assert.ThrowsAsync<SqliteException>(() => state.UpsertAgreementAsync(agreement with { DeviceId = "ghost" }, ct));
        await state.RemovePairedAsync("dev-a", ct);
        Assert.Null(await state.GetAgreementAsync("dev-a", ct));
        Assert.Empty(await state.ListDueAgreementsAsync(now.ToUnixTimeMilliseconds(), ct));

        // Nonce replay + retention prune (opportunistic, on insert of a fresh nonce).
        var t0 = now.ToUnixTimeMilliseconds();
        Assert.True(await state.TryRememberNonceAsync("nonce-1", t0, ct));
        Assert.False(await state.TryRememberNonceAsync("nonce-1", t0 + 1000, ct)); // replay
        Assert.True(await state.TryRememberNonceAsync("nonce-2", t0 + 25 * 3600_000L, ct)); // prunes nonce-1
        Assert.True(await state.TryRememberNonceAsync("nonce-1", t0 + 25 * 3600_000L + 1, ct)); // forgotten after prune
        await Assert.ThrowsAsync<ArgumentException>(() => state.TryRememberNonceAsync(" ", t0, ct));
    }

    [Fact]
    public async Task SyncPayload_ConflictRules_LwwTombstoneDeviceTieBreak_Idempotent()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var payloads = new MobileSyncPayloadStore(temp.Database);
        var ct = CancellationToken.None;

        BackupPayload Payload(string json, long stamp, string device, bool deleted = false) => new(
            1,
            new Dictionary<BackupSection, SectionData>
            {
                [BackupSection.Favorites] = new(BackupSection.Favorites, [new Fact("k1", json, stamp, device, deleted)]),
            },
            new Dictionary<string, byte[]>(StringComparer.Ordinal));

        await payloads.ApplyAsync(Payload("v1", 100, "dev-a"), ct);
        await payloads.ApplyAsync(Payload("v0-older", 50, "dev-b"), ct);            // older stamp loses
        Assert.Equal("v1", SingleFact(await payloads.ExportAsync(ct)));

        await payloads.ApplyAsync(Payload("v2-same-stamp-b", 100, "dev-b"), ct);     // equal stamp: greater device wins
        Assert.Equal("v2-same-stamp-b", SingleFact(await payloads.ExportAsync(ct)));

        await payloads.ApplyAsync(Payload("v-whatever", 100, "dev-a"), ct);          // equal stamp, smaller device loses
        Assert.Equal("v2-same-stamp-b", SingleFact(await payloads.ExportAsync(ct)));

        // Equal-stamp tombstone from the smaller device still wins over the live row.
        await payloads.ApplyAsync(Payload("{}", 100, "dev-a", deleted: true), ct);
        var exported = await payloads.ExportAsync(ct);
        Assert.True(exported.Sections[BackupSection.Favorites].Facts.Single().Deleted);

        // Re-applying the winning live fact at equal stamp does not resurrect.
        await payloads.ApplyAsync(Payload("v2-same-stamp-b", 100, "dev-b"), ct);
        Assert.True((await payloads.ExportAsync(ct)).Sections[BackupSection.Favorites].Facts.Single().Deleted);

        // Idempotent: applying the same payload again changes nothing.
        var before = await payloads.ExportAsync(ct);
        await payloads.ApplyAsync(before, ct);
        var after = await payloads.ExportAsync(ct);
        Assert.Equal(SingleFact(before), SingleFact(after));
        Assert.Equal(1, after.SchemaVersion);
    }

    [Fact]
    public async Task MigrationV6ToV7_OnPopulatedDatabase_PreservesDataAndEnablesSyncStores()
    {
        var directory = Path.Combine(Path.GetTempPath(), "owntv-tests");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}-wave6mig.db");
        try
        {
            long sourceId;
            {
                var database = new MobileDatabase(path);
                await database.MigrateAsync();
                var descriptor = new CatalogSourceDescriptor(
                    "P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true);
                var promotion = await MobileCatalogUnitOfWork.PromoteSourceAsync(
                    database, descriptor,
                    liveChannels: [new CatalogChannelDraft("news#h1", "News One", "News", "http://x/1", null, false, EpgChannelId: "news")],
                    vodTitles: [new VodTitle(new VodKey(0, "movie:1"), VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4")],
                    ct: CancellationToken.None,
                    pruneVod: false,
                    preserveProviderConfig: true);
                sourceId = promotion.SourceId;
                var epg = new MobileEpgStore(database);
                // Relative to now: ApplyAsync prunes programmes ended >7 days ago by design,
                // so a fixed past fixture would be deleted in the same transaction.
                var epgStart = DateTimeOffset.UtcNow.AddHours(-1);
                await epg.ApplyAsync(sourceId, new EpgBatch(
                [
                    new Programme("news", epgStart, epgStart.AddHours(2), "News", null, null, sourceId),
                ], epgStart), CancellationToken.None);
                var identity = await MobileDeviceIdentity.CreateAsync(database);
                Assert.Equal(32, identity.DeviceId.Length);

                // Roll back to a v6-shaped file.
                await using var connection = await database.OpenAsync();
                foreach (var sql in new[]
                {
                    "DROP TABLE IF EXISTS windows_sync_facts;",
                    "DROP TABLE IF EXISTS windows_sync_nonces;",
                    "DROP TABLE IF EXISTS windows_sync_agreements;",
                    "DROP TABLE IF EXISTS windows_sync_devices;",
                    "PRAGMA user_version = 6;",
                })
                {
                    await using var command = connection.Command(sql);
                    await command.ExecuteNonQueryAsync();
                }
            }

            SqliteConnection.ClearAllPools();
            var reopened = new MobileDatabase(path);
            await reopened.MigrateAsync();

            await using var verify = await reopened.OpenAsync();
            Assert.Equal(MobileDatabase.SchemaVersion, await ScalarAsync(verify, "PRAGMA user_version"));
            Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM sources"));
            Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM movies"));
            Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM epg_programmes"));
            Assert.Equal(1L, await ScalarAsync(verify,
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='windows_sync_facts'"));
            Assert.Equal(1L, await ScalarAsync(verify,
                "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='ix_windows_sync_facts_stamp'"));

            await MobileSyncStateStoreCheck(reopened);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch (IOException) { }
            }
        }
    }

    private static async Task MobileSyncStateStoreCheck(MobileDatabase database)
    {
        var state = new MobileSyncStateStore(database);
        var now = DateTimeOffset.UtcNow;
        await state.UpsertPairedAsync(new PairedDevice("dev-x", "X", "s3cr3t", "10.0.0.2", 8089, now), CancellationToken.None);
        await state.UpsertAgreementAsync(
            new AutoSyncAgreement("dev-x", new HashSet<string> { "Favorites" }, 1, "X", 60_000, 0, 0, 0), CancellationToken.None);
        Assert.Single(await state.ListDueAgreementsAsync(now.ToUnixTimeMilliseconds(), CancellationToken.None));
    }

    private static string SingleFact(BackupPayload payload) =>
        payload.Sections[BackupSection.Favorites].Facts.Single().Json;

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ScalarStringAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }
}
