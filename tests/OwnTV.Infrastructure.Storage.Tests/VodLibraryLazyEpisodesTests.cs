using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class VodLibraryLazyEpisodesTests
{
    [Fact]
    public async Task ListEpisodes_FetchesAndStoresShowEpisodesOnDemand()
    {
        var key = new VodKey(7, "s:show");
        var episode = new VodEpisode("e:1", key, 1, 1, "Pilot", "stalkervod:cmd");
        var query = new FakeQuery();
        var writer = new FakeWriter();
        var stalker = new FakeStalker([episode with { SeriesKey = new VodKey(0, "s:show") }]);
        var library = new VodLibraryService(query, null!, null!, stalker, writer);

        var episodes = await library.ListEpisodesAsync(key, TestContext.Current.CancellationToken);

        var loaded = Assert.Single(episodes);
        Assert.Equal("Pilot", loaded.Name);
        Assert.Equal(key, loaded.SeriesKey);
        Assert.Equal(7, writer.SourceId);
        Assert.Equal("e:1", Assert.Single(writer.Episodes).NativeId);
    }

    [Fact]
    public async Task ListEpisodes_KeepsCachedEpisodesWithoutCallingThePortal()
    {
        var key = new VodKey(7, "s:show");
        var cached = new VodEpisode("e:1", key, 1, 1, "Pilot", "stalkervod:cmd");
        var stalker = new FakeStalker([]);
        var library = new VodLibraryService(new FakeQuery([cached]), null!, null!, stalker, new FakeWriter());

        var episodes = await library.ListEpisodesAsync(key, TestContext.Current.CancellationToken);

        Assert.Single(episodes);
        Assert.False(stalker.Called);
    }

    private sealed class FakeQuery(IReadOnlyList<VodEpisode>? episodes = null) : IVodQuery
    {
        private readonly IReadOnlyList<VodEpisode> _episodes = episodes ?? [];

        public Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(VodKey seriesKey, CancellationToken ct = default) =>
            Task.FromResult(_episodes);

        public Task<IReadOnlyList<VodCategoryInfo>> ListCategoriesAsync(
            VodKind kind, bool kidsOnly = false, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<VodTitle>> ListAsync(VodFilter filter, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<int> CountAsync(
            VodKind kind, string category, string search, bool kidsOnly = false, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<VodFilterCounts> CountMatchingCategoriesAsync(string? pattern, CancellationToken ct = default) =>
            Task.FromResult(new VodFilterCounts(0, 0));

        public Task<VodTitle?> GetAsync(VodKey key, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<long> GetEpisodesSyncedAtAsync(VodKey seriesKey, CancellationToken ct = default) =>
            Task.FromResult(0L);

        public Task<VodEpisode?> GetEpisodeAsync(string nativeId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeWriter : IVodWriter
    {
        public long SourceId { get; private set; }
        public IReadOnlyList<VodEpisode> Episodes { get; private set; } = [];

        public Task UpsertEpisodesAsync(long sourceId, IReadOnlyList<VodEpisode> episodes, CancellationToken ct = default)
        {
            SourceId = sourceId;
            Episodes = episodes;
            return Task.CompletedTask;
        }

        public Task DeleteEpisodesAsync(VodKey seriesKey, IReadOnlyList<string> nativeIds, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task MarkEpisodesSyncedAsync(VodKey seriesKey, long atMs, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<VodImportResult> ReplaceSourceAsync(
            long sourceId, string providerName, IReadOnlyList<VodTitle> titles,
            IReadOnlyList<VodEpisode> episodes, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task DeleteSourceAsync(long sourceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeStalker(IReadOnlyList<VodEpisode> episodes) : IStalkerVodSource
    {
        public bool Called { get; private set; }
        public string PortalUrl => "http://portal";

        public Task<VodCatalogBatch> ListAsync(VodKind kind, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<VodCatalogBatch> ListAllAsync(
            CancellationToken ct = default,
            IProgress<PlaylistImportProgress>? progress = null) => throw new NotSupportedException();

        public Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(string nativeId, CancellationToken ct = default)
        {
            Called = true;
            return Task.FromResult(episodes);
        }

        public Task<string> ResolveStreamUrlAsync(string cmd, CancellationToken ct = default, bool isEpisode = false, int? episodeNumber = null, string? movieId = null) =>
            throw new NotSupportedException();

        public void Dispose()
        {
        }
    }
}
