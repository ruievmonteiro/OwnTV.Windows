using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class XtreamSeriesLazyEpisodesTests
{
    [Fact]
    public async Task XtreamSeries_LoadsEpisodesOnDemand_CachesAndInvalidatesOnSeriesSync()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor(
                "Xtream",
                "xtream",
                "http://panel.example",
                "http://panel.example",
                "user",
                "password",
                SyncSeries: true),
            ct);
        var seriesKey = new VodKey(source.Id, "series:42");
        var writer = new SqliteVodWriter(temp.Database);
        await writer.ReplaceSourceAsync(
            source.Id,
            source.Name,
            [new VodTitle(seriesKey, VodKind.Series, "Show", "Drama", string.Empty)],
            [],
            ct);

        var client = new FakeXtreamClient();
        var query = new SqliteVodQuery(temp.Database);
        var library = new VodLibraryService(
            query,
            new SqliteVodLibraryStore(temp.Database),
            sources: new SqliteSourceRepository(temp.Database),
            xtream: client,
            writer: writer);

        var first = await library.ListEpisodesAsync(seriesKey, ct);
        var second = await library.ListEpisodesAsync(seriesKey, ct);

        var episode = Assert.Single(first);
        Assert.Equal("e:1", episode.NativeId);
        Assert.Equal("Pilot", episode.Name);
        Assert.Equal(1, client.EpisodeCalls);
        Assert.Single(second);
        Assert.Equal(1, client.EpisodeCalls);

        await writer.InvalidateEpisodeCachesAsync(source.Id, ct);
        await library.ListEpisodesAsync(seriesKey, ct);
        Assert.Equal(2, client.EpisodeCalls);
    }

    [Fact]
    public async Task XtreamSeries_Off_DoesNotFetchEpisodes()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor(
                "Xtream",
                "xtream",
                "http://panel.example",
                "http://panel.example",
                "user",
                "password",
                SyncSeries: false),
            ct);
        var seriesKey = new VodKey(source.Id, "series:42");
        var writer = new SqliteVodWriter(temp.Database);
        await writer.ReplaceSourceAsync(
            source.Id,
            source.Name,
            [new VodTitle(seriesKey, VodKind.Series, "Show", "Drama", string.Empty)],
            [],
            ct);

        var client = new FakeXtreamClient();
        var library = new VodLibraryService(
            new SqliteVodQuery(temp.Database),
            new SqliteVodLibraryStore(temp.Database),
            sources: new SqliteSourceRepository(temp.Database),
            xtream: client,
            writer: writer);

        _ = await library.ListEpisodesAsync(seriesKey, ct);
        Assert.Equal(0, client.EpisodeCalls);
    }

    [Fact]
    public void EpisodeMerge_PreservesStableIdsAndExistingAirDate()
    {
        var key = new VodKey(1, "series:1");
        var existing = new VodEpisode("e:1", key, 1, 1, "Pilot", "old-url", AirDate: "2024-01-01");
        var incoming = new VodEpisode("e:1", key, 1, 1, "Pilot renamed", "new-url", AirDate: null);
        var removed = new VodEpisode("e:2", key, 1, 2, "Removed", "old-url-2");

        var plan = VodEpisodeMerge.Plan([existing, removed], [incoming]);

        var update = Assert.Single(plan.Updates);
        Assert.Equal(existing.NativeId, update.NativeId);
        Assert.Equal("2024-01-01", update.AirDate);
        Assert.Contains(removed.NativeId, plan.DeleteIds);
        Assert.Empty(plan.Inserts);
    }

    [Fact]
    public void EpisodeCache_RefreshRules_MatchCore()
    {
        Assert.True(VodEpisodeMerge.ShouldRefreshEpisodes(0, 1, 1));
        Assert.True(VodEpisodeMerge.ShouldRefreshEpisodes(1, 0, 1));
        Assert.False(VodEpisodeMerge.ShouldRefreshEpisodes(1, 1_000, 1_000 + VodEpisodeMerge.EpisodeCacheTtlMs - 1));
        Assert.True(VodEpisodeMerge.ShouldRefreshEpisodes(1, 1_000, 1_000 + VodEpisodeMerge.EpisodeCacheTtlMs));
        Assert.True(VodEpisodeMerge.ShouldRefreshEpisodes(1, 1_000, 999));
    }

    private sealed class FakeXtreamClient : IXtreamClient
    {
        public int EpisodeCalls { get; private set; }

        public Task<IReadOnlyList<XtreamEpisode>> EpisodesAsync(XtreamAccount account, string seriesId, CancellationToken ct = default)
        {
            EpisodeCalls++;
            return Task.FromResult<IReadOnlyList<XtreamEpisode>>(
            [
                new XtreamEpisode("1", 1, 1, "Pilot", "mp4", null, null),
            ]);
        }

        public Task<XtreamAccountDetails> AccountStatusAsync(XtreamAccount account, CancellationToken ct = default) =>
            Task.FromResult(new XtreamAccountDetails(null, true, 1, 0, "Active", true, false, null));

        public Task<bool> IsXtreamAccountAsync(XtreamAccount account, CancellationToken ct = default) => Task.FromResult(true);

        public async IAsyncEnumerable<XtreamCategory> CategoriesAsync(
            XtreamAccount account,
            string kind,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield break;
        }

        public async IAsyncEnumerable<XtreamLiveStream> LiveStreamsAsync(
            XtreamAccount account,
            string? categoryId = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield break;
        }

        public async IAsyncEnumerable<XtreamVod> VodStreamsAsync(
            XtreamAccount account,
            string? categoryId = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield break;
        }

        public async IAsyncEnumerable<XtreamSeries> SeriesAsync(
            XtreamAccount account,
            string? categoryId = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield break;
        }

        public Task<IReadOnlyList<XtreamScheduleEntry>> ScheduleAsync(XtreamAccount account, string streamId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<XtreamScheduleEntry>>([]);

        public Task<IReadOnlyList<XtreamScheduleEntry>> ShortEpgAsync(XtreamAccount account, string streamId, int limit, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<XtreamScheduleEntry>>([]);

        public Task<HlsProbeResult> ProbeHlsAsync(XtreamAccount account, string? knownStreamId = null, CancellationToken ct = default) =>
            Task.FromResult(new HlsProbeResult(HlsProbeKind.Inconclusive));
    }
}
