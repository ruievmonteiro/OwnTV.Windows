using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Wave 4 EPG persistence: atomic batch promotion into Room epg_channels/epg_programmes,
/// catch-up extensions, pruning, guide-window queries with feed priority, feed registry
/// lifecycle (negative ids, merge remap), settings validation, MobileFlow emission and
/// restart persistence — all on MobileDatabase only.
/// </summary>
public sealed class MobileEpgTests
{
    // Relative to now: ApplyAsync prunes programmes ended >7 days ago by design, so a
    // fixed past fixture would be deleted in the same transaction (see Fase 7.1/10.1).
    private static readonly DateTimeOffset Now =
        DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    [Fact]
    public async Task Apply_PromotesAtomically_UpsertsPreservingIds_PruneCatchupStamp()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var store = new MobileEpgStore(temp.Database);
        var ct = CancellationToken.None;

        // Seed a stale programme that the apply-time prune (stop < now-7d) must remove.
        await using (var connection = await temp.Database.OpenAsync())
        {
            await EpgDao.UpsertProgrammesAsync(connection,
            [
                new EpgProgrammeEntity
                {
                    SourceId = 5, EpgChannelId = "news", StartMs = (Now - TimeSpan.FromDays(9)).ToUnixTimeMilliseconds(),
                    StopMs = (Now - TimeSpan.FromDays(9) + TimeSpan.FromHours(1)).ToUnixTimeMilliseconds(), Title = "Stale",
                },
            ], ct);
        }

        var batch = new EpgBatch(
        [
            new Programme("news", Now - TimeSpan.FromMinutes(30), Now + TimeSpan.FromMinutes(30), "News Hour", "desc", "http://catchup/news", 5),
            new Programme("news", Now + TimeSpan.FromMinutes(30), Now + TimeSpan.FromHours(1.5), "Next Show", null, null, 5),
            new Programme("sports", Now - TimeSpan.FromMinutes(10), Now + TimeSpan.FromMinutes(50), "Match", null, null, 5),
        ],
        FetchedAtUtc: Now);
        var written = await store.ApplyAsync(5, batch, ct);
        Assert.Equal(3, written);
        Assert.Equal(Now, await store.LastUpdatedAsync(ct));

        await using var verifyConnection = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(verifyConnection, "SELECT COUNT(*) FROM epg_channels WHERE sourceId=5 AND epgChannelId='news'"));
        Assert.Equal(3L, await ScalarAsync(verifyConnection, "SELECT COUNT(*) FROM epg_programmes WHERE sourceId=5"));
        Assert.Equal(1L, await ScalarAsync(verifyConnection,
            "SELECT COUNT(*) FROM windows_programme_extensions x JOIN epg_programmes p ON p.id=x.programmeId WHERE x.catchupUrl='http://catchup/news'"));
        var firstId = await ScalarAsync(verifyConnection, "SELECT id FROM epg_programmes WHERE title='News Hour'");

        // Re-apply with a renamed first programme: same row id, stale programme already pruned.
        var renamed = new EpgBatch(
        [
            new Programme("news", Now - TimeSpan.FromMinutes(30), Now + TimeSpan.FromMinutes(20), "News Hour HD", null, null, 5),
        ],
        FetchedAtUtc: Now + TimeSpan.FromMinutes(1));
        await store.ApplyAsync(5, renamed, ct);
        Assert.Equal(firstId, await ScalarAsync(verifyConnection, "SELECT id FROM epg_programmes WHERE title='News Hour HD'"));
        Assert.Equal(3L, await ScalarAsync(verifyConnection, "SELECT COUNT(*) FROM epg_programmes WHERE sourceId=5"));
        Assert.Equal(0L, await ScalarAsync(verifyConnection,
            "SELECT COUNT(*) FROM windows_programme_extensions WHERE catchupUrl IS NOT NULL AND programmeId = " + firstId)); // cleared when null
    }

    [Fact]
    public async Task Apply_CancelledMidBatch_RollsBackEverything()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var store = new MobileEpgStore(temp.Database);
        var batch = new EpgBatch(
        [
            new Programme("news", Now, Now + TimeSpan.FromHours(1), "A", null, null, 5),
            new Programme("news", Now + TimeSpan.FromHours(1), Now + TimeSpan.FromHours(2), "B", null, null, 5),
        ],
        FetchedAtUtc: Now);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ApplyAsync(5, batch, cts.Token));

        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM epg_programmes"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM epg_channels"));
        Assert.Null(await store.LastUpdatedAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ProgrammeQuery_WindowOverlap_Order_FeedPriority_CurrentNext()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var feeds = new MobileEpgFeedStore(temp.Database);
        var store = new MobileEpgStore(temp.Database);
        var query = new MobileProgrammeQuery(temp.Database, feeds);
        var ct = CancellationToken.None;
        var feed = await feeds.AddAsync("Feed", "https://epg.test/x.xml", null, sourceId: 9, ct);

        // Source programme (id 9) and overlapping feed programme (negative id) for the same slot.
        await store.ApplyAsync(9, new EpgBatch(
        [
            new Programme("news", Now - TimeSpan.FromMinutes(30), Now + TimeSpan.FromMinutes(30), "Source News", null, "http://catchup/src", 9),
            new Programme("news", Now + TimeSpan.FromMinutes(30), Now + TimeSpan.FromHours(1.5), "Later", null, null, 9),
            new Programme("sports", Now - TimeSpan.FromHours(2), Now - TimeSpan.FromMinutes(10), "Earlier Match", null, null, 9),
        ], Now), ct);
        await store.ApplyAsync(feed.Id, new EpgBatch(
        [
            new Programme("news", Now - TimeSpan.FromMinutes(30), Now + TimeSpan.FromMinutes(30), "Feed News", null, null, feed.Id),
        ], Now), ct);

        var window = new GuideWindow(["news"], Now - TimeSpan.FromHours(1), Now + TimeSpan.FromHours(3));
        var items = await query.ListAsync(window, ct);
        // Feed wins the overlap (priority resolution), non-overlapping source row kept.
        Assert.Equal(["Feed News", "Later"], items.Select(p => p.Title).ToArray());
        Assert.Equal(feed.Id, items[0].SourceId);

        // StreamAsync preserves the raw rows (priority applies only to ListAsync materialization).
        var streamed = new List<Programme>();
        await foreach (var programme in query.StreamAsync(window, ct))
        {
            streamed.Add(programme);
        }
        Assert.Equal(3, streamed.Count);
        Assert.Contains(streamed, p => p.Title == "Source News" && p.CatchupUrl == "http://catchup/src");

        // Window excludes programmes fully outside it.
        var narrow = await query.ListAsync(new GuideWindow(["news"], Now + TimeSpan.FromHours(2), Now + TimeSpan.FromHours(3)), ct);
        Assert.Empty(narrow);

        // Current/next via Room DAO semantics over the same tables.
        await using var connection = await temp.Database.OpenAsync();
        var previous = await EpgDao.PreviousProgrammeAsync(connection, "sports", Now.ToUnixTimeMilliseconds(), ct);
        Assert.Equal("Earlier Match", previous!.Title); // last programme stopped at/before now
        var next = await EpgDao.UpcomingAsync(connection, "news", Now.ToUnixTimeMilliseconds(), limit: 5, ct);
        Assert.Contains(next, p => p.Title == "Later");
    }

    [Fact]
    public async Task FeedStore_Lifecycle_NegativeIds_Move_Link_Remove_MergeRemap()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var feeds = new MobileEpgFeedStore(temp.Database);
        var epg = new MobileEpgStore(temp.Database);
        var ct = CancellationToken.None;

        var first = await feeds.AddAsync("Feed One", "https://epg.test/one.xml", "UA", sourceId: 9, ct);
        var second = await feeds.AddAsync("Feed Two", "https://epg.test/two.xml", null, ct: ct);
        Assert.Equal(-1, first.Id);
        Assert.Equal(-2, second.Id);
        Assert.Equal([first.Id, second.Id], (await feeds.ListAsync(ct)).Select(f => f.Id).ToArray());

        await epg.ApplyAsync(first.Id, new EpgBatch(
        [
            new Programme("news", Now, Now + TimeSpan.FromHours(1), "Feed Show", null, null, first.Id),
        ], Now), ct);

        Assert.True(await feeds.MoveAsync(second.Id, up: true, ct));
        Assert.Equal([second.Id, first.Id], (await feeds.ListAsync(ct)).Select(f => f.Id).ToArray());

        await feeds.MarkAsync(first.Id, 12345, null, ct);
        await feeds.MarkErrorAsync(second.Id, "boom", ct);
        var marked = await feeds.GetAsync(first.Id, ct);
        Assert.Equal(12345, marked!.LastSyncAtMs);
        Assert.Equal("boom", (await feeds.GetAsync(second.Id, ct))!.LastError);

        // JSON merge by URL: incoming id -99 maps to existing -1; programmes stay attached.
        var json = $$"""[{"id":-99,"name":"Feed One Renamed","url":"https://epg.test/one.xml"}]""";
        var remap = await feeds.MergeJsonAsync(json, ct);
        Assert.Equal(-1, remap[-99]);
        Assert.Equal("Feed One Renamed", (await feeds.GetAsync(first.Id, ct))!.Name);
        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM epg_programmes WHERE sourceId={first.Id}"));
        }

        // RemoveBySource removes linked feed + its programmes/channels; manual feeds stay.
        await feeds.RemoveBySourceAsync(9, ct);
        Assert.Equal([second.Id], (await feeds.ListAsync(ct)).Select(f => f.Id).ToArray());
        await using (var connection = await temp.Database.OpenAsync())
        {
            Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM epg_programmes WHERE sourceId={first.Id}"));
            Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM epg_channels WHERE sourceId={first.Id}"));
        }

        await feeds.RemoveAsync(second.Id, ct);
        Assert.Empty(await feeds.ListAsync(ct));
    }

    [Fact]
    public async Task EpgSettings_RoundTrip_Validation_AndStalkerMacs()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var store = new MobileEpgSettingsStore(temp.Database);
        var ct = CancellationToken.None;

        var settings = new EpgSettings("https://portal.test/stalker_portal/", "tok", "map", "http://x/{id}.ts",
            "AA:BB", RefreshHours: 12, SerialNumber: "SER1", Login: "user", Password: "secret");
        await store.SaveAsync(settings, ct);
        var loaded = await store.LoadAsync(ct);
        Assert.Equal(settings.PortalUrl, loaded.PortalUrl);
        Assert.Equal("tok", loaded.Token);
        Assert.Equal(12, loaded.RefreshHours);
        Assert.Equal("SER1", loaded.SerialNumber);
        Assert.Equal("user", loaded.Login);
        Assert.Equal("secret", loaded.Password);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SaveAsync(settings with { PortalUrl = "not-a-url" }, ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SaveAsync(settings with { StreamTemplate = "http://x/no-placeholder" }, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.SaveAsync(settings with { RefreshHours = 0 }, ct));

        await store.SaveStalkerMacAsync("https://Portal.Test/c/", "00:1A:2B", ct);
        var macs = await store.LoadStalkerMacsAsync(ct);
        Assert.Equal("00:1A:2B", macs["https://portal.test/c"]);
    }

    [Fact]
    public async Task Integration_FeedApply_GuideQuery_FlowEmission_RestartPersistence()
    {
        var directory = Path.Combine(Path.GetTempPath(), "owntv-tests");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}-wave4.db");
        var ct = CancellationToken.None;
        try
        {
            long feedId;
            {
                var database = new MobileDatabase(path);
                await database.MigrateAsync();
                var feeds = new MobileEpgFeedStore(database);
                var feed = await feeds.AddAsync("Feed", "https://epg.test/x.xml", null, ct: ct);
                feedId = feed.Id;

                // MobileFlow emission on committed apply.
                var sawProgramme = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var subscription = database
                    .Observe(async (connection, token) =>
                    {
                        await using var command = connection.Command("SELECT COUNT(*) FROM epg_programmes");
                        return Convert.ToInt64(await command.ExecuteScalarAsync(token), System.Globalization.CultureInfo.InvariantCulture);
                    }, "epg_programmes")
                    .Subscribe(new DelegatingObserver<long>(count =>
                    {
                        if (count >= 1)
                        {
                            sawProgramme.TrySetResult();
                        }
                    }));

                var store = new MobileEpgStore(database);
                await store.ApplyAsync(feed.Id, new EpgBatch(
                [
                    new Programme("news", Now - TimeSpan.FromMinutes(15), Now + TimeSpan.FromMinutes(45), "Evening News", "desc", "http://catchup/n", feed.Id),
                ], Now), ct);
                var completed = await Task.WhenAny(sawProgramme.Task, Task.Delay(TimeSpan.FromSeconds(10)));
                Assert.Same(sawProgramme.Task, completed);
            }

            SqliteConnection.ClearAllPools();
            var reopened = new MobileDatabase(path);
            await reopened.MigrateAsync();
            var query = new MobileProgrammeQuery(reopened, new MobileEpgFeedStore(reopened));
            var window = new GuideWindow(["news"], Now - TimeSpan.FromHours(1), Now + TimeSpan.FromHours(2));
            var items = await query.ListAsync(window, ct);
            var programme = Assert.Single(items);
            Assert.Equal("Evening News", programme.Title);
            Assert.Equal(feedId, programme.SourceId);
            Assert.Equal("http://catchup/n", programme.CatchupUrl);
            Assert.Equal(Now, await new MobileEpgStore(reopened).LastUpdatedAsync(ct));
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
    public async Task FeedExportJson_CarriesFeedsWithoutTheirLocalSourceLink()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var feeds = new MobileEpgFeedStore(temp.Database);
        await feeds.AddAsync("Linked", "https://epg.test/linked.xml", null, sourceId: 9, CancellationToken.None);

        var json = await feeds.ExportJsonAsync(CancellationToken.None);

        using var document = System.Text.Json.JsonDocument.Parse(json);
        var feed = Assert.Single(document.RootElement.EnumerateArray());
        Assert.False(feed.TryGetProperty("sourceId", out _));
        Assert.Equal("https://epg.test/linked.xml", feed.GetProperty("url").GetString());
    }

    private sealed class DelegatingObserver<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) => throw error;
        public void OnNext(T value) => onNext(value);
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }
}
