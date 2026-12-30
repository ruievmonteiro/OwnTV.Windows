using System.Reflection;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Wave 2 acceptance: full provider imports (M3U/Xtream/Stalker) are read back exclusively through
/// the Mobile read layer, re-imports update/remove consistently, MobileFlow re-emits after commit,
/// and no Mobile Catalog consumer depends on the legacy StorageDatabase.
/// </summary>
public sealed class MobileCatalogAcceptanceTests
{
    [Fact]
    public async Task M3u_FullLifecycle_Import_Query_Repeat_Incremental_Remove_RollbackRetry_Flow()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var importer = new MobileM3uPlaylistImporter(temp.Database);
        var channels = new MobileChannelQuery(temp.Database);
        var categories = new MobileCategoryQuery(temp.Database);
        var vod = new MobileVodQuery(temp.Database);
        var sources = new MobileSourceRepository(temp.Database);
        var stats = new MobileCatalogStats(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var ct = CancellationToken.None;

        const string v1 = """
            #EXTM3U
            #EXTINF:-1 tvg-id="news" group-title="News",News One
            http://x/news1
            #EXTINF:-1 tvg-id="sports" group-title="Sports",Sports One
            http://x/sports1
            #EXTINF:-1 type="vod" group-title="Films",Movie One
            http://x/movie1.mp4
            #EXTINF:-1 type="series" group-title="Drama",Show S01E01 - Pilot
            http://x/ep1.mp4
            #EXTINF:-1 type="series" group-title="Drama",Show S01E02 - Second
            http://x/ep2.mp4
            """;

        var first = await importer.ImportAllAsync(Request(v1, replace: true, prune: true), profileIds: [profileId]);
        var sourceId = first.Channels.SourceId;

        // Read back through the new repositories only.
        Assert.Equal("m3u", Assert.Single(await sources.ListAsync(ct)).Kind);
        Assert.Equal(["News", "Sports"], (await categories.ListAsync(sourceId, ct)).Select(c => c.Name).ToArray());
        Assert.Equal(2, await CountChannelsAsync(channels, ct));
        Assert.Equal(["Movie One"], (await vod.ListAsync(new VodFilter(VodKind.Movie), ct)).Select(t => t.Name).ToArray());
        var seriesKey = new VodKey(sourceId, Assert.Single(await vod.ListAsync(new VodFilter(VodKind.Series), ct)).Key.NativeId);
        Assert.Equal(2, (await vod.ListEpisodesAsync(seriesKey, ct)).Count);
        Assert.Equal(new CatalogCounts(1, 2, 2), await stats.GetCountsAsync(ct));
        var ids1 = (await vod.ListAsync(new VodFilter(VodKind.Movie), ct))[0].Key;

        // MobileFlow: re-emission after a committed re-import that changes the channel count.
        var sawThree = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var emissions = new List<long>();
        var observer = new DelegatingObserver<long>(count =>
        {
            lock (emissions)
            {
                emissions.Add(count);
            }

            if (count == 3)
            {
                sawThree.TrySetResult();
            }
        }, error => sawThree.TrySetException(new InvalidOperationException("Flow error: " + error.Message, error)));
        using var subscription = temp.Database
            .Observe(async (connection, token) =>
            {
                await using var command = connection.Command("SELECT COUNT(*) FROM channels");
                return Convert.ToInt64(await command.ExecuteScalarAsync(token), System.Globalization.CultureInfo.InvariantCulture);
            }, "channels")
            .Subscribe(observer);

        const string v2 = """
            #EXTM3U
            #EXTINF:-1 tvg-id="news" group-title="News",News One
            http://x/news1
            #EXTINF:-1 tvg-id="sports" group-title="Sports",Sports One
            http://x/sports1
            #EXTINF:-1 tvg-id="movies" group-title="Entertainment",Movies Channel
            http://x/movies1
            #EXTINF:-1 type="vod" group-title="Films",Movie Two
            http://x/movie2.mp4
            #EXTINF:-1 type="series" group-title="Drama",Show S01E01 - Pilot
            http://x/ep1.mp4
            #EXTINF:-1 type="series" group-title="Drama",Show S01E02 - Second
            http://x/ep2.mp4
            #EXTINF:-1 type="series" group-title="Drama",Show S01E03 - Third
            http://x/ep3.mp4
            """;
        await importer.ImportAllAsync(Request(v2, replace: true, prune: true), profileIds: [profileId]);
        try
        {
            await AwaitAsync(sawThree.Task);
        }
        catch (Exception ex)
        {
            lock (emissions)
            {
                throw new InvalidOperationException("Flow emissions: " + string.Join(",", emissions), ex);
            }
        }

        // Incremental add + stale removal are visible; retained movie was replaced by Movie Two
        // (movie:1 pruned), series gained episode 3, channel count grew via Flow above.
        Assert.Equal(3, await CountChannelsAsync(channels, ct));
        Assert.Equal(["Movie Two"], (await vod.ListAsync(new VodFilter(VodKind.Movie), ct)).Select(t => t.Name).ToArray());
        Assert.NotEqual(ids1, (await vod.ListAsync(new VodFilter(VodKind.Movie), ct))[0].Key);
        Assert.Equal(3, (await vod.ListEpisodesAsync(seriesKey, ct)).Count);

        // Repeated identical import keeps ids stable.
        await importer.ImportAllAsync(Request(v2, replace: true, prune: true), profileIds: [profileId]);
        Assert.Equal(3, await CountChannelsAsync(channels, ct));
        Assert.Equal(3, (await vod.ListEpisodesAsync(seriesKey, ct)).Count);

        // Injected promotion failure restores the exact pre-import state; retry works.
        var before = await SnapshotNamesAsync(temp.Database);
        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ImportAllAsync(
            Request(v1, replace: true, prune: true),
            metadata: (conn, id, token) => throw new InvalidOperationException("injected M3U promotion failure")));
        Assert.Equal(before, await SnapshotNamesAsync(temp.Database));
        await importer.ImportAllAsync(Request(v2, replace: true, prune: true), profileIds: [profileId]);
        Assert.Equal(before, await SnapshotNamesAsync(temp.Database));
    }

    [Fact]
    public async Task Xtream_FullLifecycle_DeferredSeries_SyncRemainder_EpisodesOnDemand()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var client = new FakeXtreamClient
        {
            Episodes = [new XtreamEpisode("101", 1, 1, "Pilot", "mp4", 1_709_164_800_000, "https://img/ep1.jpg")],
        };
        var importer = new MobileXtreamCatalogImporter(client, temp.Database);
        var vod = new MobileVodQuery(temp.Database);
        var channels = new MobileChannelQuery(temp.Database);
        var sources = new MobileSourceRepository(temp.Database);
        var ct = CancellationToken.None;

        var request = new XtreamImportRequest(
            "Panel", "http://panel.example", "user", "password",
            ReplaceExisting: true,
            Live: SyncScopeChoice.Now,
            Movies: SyncScopeChoice.Now,
            Series: SyncScopeChoice.Later);
        var result = await importer.ImportAsync(request, ct: ct);
        var sourceId = result.Channels.SourceId;

        Assert.Equal(1, await CountChannelsAsync(channels, ct));
        Assert.Equal(["Panel Movie"], (await vod.ListAsync(new VodFilter(VodKind.Movie), ct)).Select(t => t.Name).ToArray());
        Assert.Empty(await vod.ListAsync(new VodFilter(VodKind.Series), ct)); // deferred
        Assert.True((await sources.GetAsync(sourceId, ct))!.SyncSeries); // enabled, just not fetched yet

        await importer.SyncRemainderAsync(sourceId, request, live: false, movies: false, series: true, ct);
        var series = Assert.Single(await vod.ListAsync(new VodFilter(VodKind.Series), ct));
        Assert.Equal("Panel Show", series.Name);
        Assert.Empty(await vod.ListEpisodesAsync(series.Key, ct)); // still lazy

        await importer.ImportSeriesEpisodesAsync(sourceId, "42");
        var episodes = await vod.ListEpisodesAsync(series.Key, ct);
        Assert.Equal(["Pilot"], episodes.Select(e => e.Name).ToArray());
        Assert.Equal("2024-02-29", episodes[0].AirDate);
    }

    [Fact]
    public async Task Stalker_FullLifecycle_LiveAndVod_ReadBackThroughMobileQueries()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var portal = new FakePortal("http://portal/stalker_portal",
        [
            new StalkerChannel("chan1", "news", "News One", "News", null, false, "ffmpeg http://x/chan1_"),
        ]);
        var vodSource = new FakeVodSource("http://portal/stalker_portal",
        [
            new VodTitle(new VodKey(0, "m:1"), VodKind.Movie, "Portal Film", "Movies", "stalkervod:cmd1"),
            new VodTitle(new VodKey(0, "s:7"), VodKind.Series, "Portal Show", "Series", "stalkervod:cmd7"),
        ]);
        var channels = new MobileChannelQuery(temp.Database);
        var vod = new MobileVodQuery(temp.Database);
        var ct = CancellationToken.None;

        await new MobileStalkerCatalogImporter(portal, temp.Database)
            .ImportAsync(new StalkerImportRequest("Portal"), ct: ct);
        await new MobileStalkerVodImporter(vodSource, temp.Database)
            .ImportAsync(new VodImportRequest("Portal", VodKind.Movie, ReplaceExisting: true), ct);

        Assert.Equal(["news"], await channels.ListEpgKeysAsync(ct));
        Assert.Equal(new Dictionary<string, string> { ["chan1"] = "news" },
            await channels.ListStalkerChannelIdsAsync(Assert.Single(await new MobileSourceRepository(temp.Database).ListAsync(ct)).Id, ct));
        Assert.Equal(["Portal Film"], (await vod.ListAsync(new VodFilter(VodKind.Movie), ct)).Select(t => t.Name).ToArray());
        Assert.Equal(["Portal Show"], (await vod.ListAsync(new VodFilter(VodKind.Series), ct)).Select(t => t.Name).ToArray());

        vodSource.Episodes =
        [
            new VodEpisode("e:7:1:1:fp", new VodKey(0, "s:7"), 1, 1, "Pilot", "stalkervod:ep", "https://img/ep.jpg", AirDate: "2024-02-29"),
        ];
        var sourceId = Assert.Single(await new MobileSourceRepository(temp.Database).ListAsync(ct)).Id;
        await new MobileStalkerVodImporter(vodSource, temp.Database).ImportSeriesEpisodesAsync(sourceId, "s:7", ct);
        Assert.Equal(["Pilot"], (await vod.ListEpisodesAsync(new VodKey(sourceId, "s:7"), ct)).Select(e => e.Name).ToArray());
    }

    [Fact]
    public async Task M3uVodOnly_ImportVodAsync_IgnoresLiveEntries_AndInterfaceMatches()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var importer = new MobileM3uPlaylistImporter(temp.Database);
        var ct = CancellationToken.None;
        const string playlist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="news" group-title="News",News One
            http://x/news1
            #EXTINF:-1 type="vod" group-title="Films",Movie One
            http://x/movie1.mp4
            #EXTINF:-1 type="series" group-title="Drama",Show S01E01 - Pilot
            http://x/ep1.mp4
            """;
        var request = new VodImportRequest(
            "Playlist", VodKind.Movie, ReplaceExisting: true)
        {
            Content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(playlist)),
        };

        // Concrete VOD-only path: Live entries are ignored, titles/episodes promoted.
        var result = await importer.ImportVodAsync(request, ct);
        Assert.Equal(2, result.Titles);
        Assert.Equal(1, result.Episodes);
        var vod = new MobileVodQuery(temp.Database);
        Assert.Equal(["Movie One"], (await vod.ListAsync(new VodFilter(VodKind.Movie), ct)).Select(t => t.Name).ToArray());
        Assert.Equal(0, await CountChannelsAsync(new MobileChannelQuery(temp.Database), ct));

        // Same content through the IVodImporter port resolves identically (idempotent re-import).
        var secondRequest = new VodImportRequest(
            "Playlist", VodKind.Movie, ReplaceExisting: true)
        {
            Content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(playlist)),
        };
        var viaInterface = await ((IVodImporter)importer).ImportAsync(secondRequest, ct);
        Assert.Equal(result.Titles, viaInterface.Titles);
        Assert.Single(await vod.ListAsync(new VodFilter(VodKind.Movie), ct));
    }

    [Fact]
    public void MobileCatalogConsumers_HaveNoStorageDatabaseDependency()
    {
        var catalogTypes = new[]
        {
            typeof(MobileSourceRepository),
            typeof(MobileCategoryQuery),
            typeof(MobileChannelQuery),
            typeof(MobileVodQuery),
            typeof(MobileCatalogStats),
            typeof(MobileSourceFilterStore),
            typeof(MobileM3uPlaylistImporter),
            typeof(MobileXtreamCatalogImporter),
            typeof(MobileStalkerCatalogImporter),
            typeof(MobileStalkerVodImporter),
            typeof(MobileStalkerSources),
            typeof(MobileM3uSources),
        };

        // Wave 7: the legacy StorageDatabase type no longer exists, so this guard now asserts
        // by name that no Mobile catalog consumer references it (compile-time impossibility
        // for the type itself; the name check also catches a future reintroduction).
        foreach (var type in catalogTypes)
        {
            foreach (var ctor in type.GetConstructors())
            {
                Assert.DoesNotContain(ctor.GetParameters(),
                    parameter => parameter.ParameterType.Name == "StorageDatabase");
            }

            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                Assert.NotEqual("StorageDatabase", field.FieldType.Name);
            }
        }
    }

    private static PlaylistImportRequest Request(string content, bool replace, bool prune) =>
        new(
            "Playlist",
            SourceUrl: "https://example.test/list.m3u",
            Content: new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)),
            ReplaceExistingChannels: replace,
            PruneMissingVod: prune,
            Kind: "m3u");

    private static async Task<int> CountChannelsAsync(MobileChannelQuery query, CancellationToken ct)
    {
        var count = 0;
        await foreach (var _ in query.StreamAsync(new ChannelFilter(null, null, null, 10_000), ct))
        {
            count++;
        }

        return count;
    }

    private static async Task<string> SnapshotNamesAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        var parts = new List<string>();
        foreach (var table in new[] { "sources", "channels", "movies", "series", "episodes", "categories" })
        {
            await using var command = connection.Command($"SELECT name FROM {table} ORDER BY name");
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                parts.Add(table + ":" + reader.GetString(0));
            }
        }

        return string.Join("\n", parts);
    }

    private static async Task<long> SeedProfileAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES('P',0,0,0,1) RETURNING id");
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task AwaitAsync(Task task)
    {
        var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(task, completed);
        await task;
    }

    private sealed class DelegatingObserver<T>(Action<T> onNext, Action<Exception>? onError = null) : IObserver<T>
    {
        public void OnCompleted() { }
        public void OnError(Exception error)
        {
            if (onError is not null)
            {
                onError(error);
                return;
            }

            throw error;
        }
        public void OnNext(T value) => onNext(value);
    }

    private sealed class FakePortal(string portalUrl, IReadOnlyList<StalkerChannel> channels)
        : IStalkerPortalSource
    {
        public string PortalUrl => portalUrl;
        public IReadOnlyList<StalkerChannel> Channels { get; set; } = channels;
        public Task<IReadOnlyList<StalkerChannel>> ListChannelsAsync(CancellationToken ct = default) =>
            Task.FromResult(Channels);
        public Task<string> ResolveStreamUrlAsync(string channelId, string cmd, CancellationToken ct = default) =>
            Task.FromResult("http://cdn/" + channelId);
        public void Dispose() { }
    }

    private sealed class FakeVodSource(string portalUrl, IReadOnlyList<VodTitle> titles) : IStalkerVodSource
    {
        public string PortalUrl => portalUrl;
        public IReadOnlyList<VodEpisode> Episodes { get; set; } = [];
        public Task<VodCatalogBatch> ListAsync(VodKind kind, CancellationToken ct = default) =>
            Task.FromResult(new VodCatalogBatch(titles.Where(t => t.Kind == kind).ToArray(), Episodes));
        public Task<VodCatalogBatch> ListAllAsync(CancellationToken ct = default, IProgress<PlaylistImportProgress>? progress = null) =>
            Task.FromResult(new VodCatalogBatch(titles, []));
        public Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(string nativeId, CancellationToken ct = default) =>
            Task.FromResult(Episodes);
        public Task<string> ResolveStreamUrlAsync(string cmd, CancellationToken ct = default, bool isEpisode = false, int? episodeNumber = null, string? movieId = null) =>
            Task.FromResult("http://cdn/" + cmd);
        public void Dispose() { }
    }

    private sealed class FakeXtreamClient : IXtreamClient
    {
        public IReadOnlyList<XtreamEpisode> Episodes { get; set; } = [];

        public Task<XtreamAccountDetails> AccountStatusAsync(XtreamAccount account, CancellationToken ct = default) =>
            Task.FromResult(new XtreamAccountDetails(null, true, 1, 0, "Active", true, false, null));

        public Task<bool> IsXtreamAccountAsync(XtreamAccount account, CancellationToken ct = default) =>
            Task.FromResult(true);

        public async IAsyncEnumerable<XtreamCategory> CategoriesAsync(XtreamAccount account, string kind, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            if (kind == "live") { yield return new XtreamCategory("1", "Live"); }
            else if (kind == "vod") { yield return new XtreamCategory("10", "Films"); }
            else { yield return new XtreamCategory("20", "Shows"); }
        }

        public async IAsyncEnumerable<XtreamLiveStream> LiveStreamsAsync(XtreamAccount account, string? categoryId = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new XtreamLiveStream("5", "Panel Live", null, "panel1", "1", 1);
        }

        public async IAsyncEnumerable<XtreamVod> VodStreamsAsync(XtreamAccount account, string? categoryId = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new XtreamVod("9", "Panel Movie", null, 7, null, "10", "mp4", 1_700_000_000);
        }

        public async IAsyncEnumerable<XtreamSeries> SeriesAsync(XtreamAccount account, string? categoryId = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new XtreamSeries("42", "Panel Show", null, null, 8, "20", 2024, 1_700_000_000, null);
        }

        public Task<IReadOnlyList<XtreamEpisode>> EpisodesAsync(XtreamAccount account, string seriesId, CancellationToken ct = default) =>
            Task.FromResult(Episodes);

        public Task<IReadOnlyList<XtreamScheduleEntry>> ScheduleAsync(XtreamAccount account, string streamId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<XtreamScheduleEntry>>([]);

        public Task<IReadOnlyList<XtreamScheduleEntry>> ShortEpgAsync(XtreamAccount account, string streamId, int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<XtreamScheduleEntry>>([]);

        public Task<HlsProbeResult> ProbeHlsAsync(XtreamAccount account, string? knownStreamId = null, CancellationToken ct = default) =>
            Task.FromResult(new HlsProbeResult(HlsProbeKind.Inconclusive));
    }
}
