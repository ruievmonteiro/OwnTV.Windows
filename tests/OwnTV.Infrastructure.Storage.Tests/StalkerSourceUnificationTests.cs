using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class StalkerSourceUnificationTests
{
    private const string PortalUrl = "http://portal/stalker_portal/c";

    [Fact]
    public async Task VodImport_ReusesStalkerSourceAndMergesLegacyVod()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var sources = new SqliteSourceRepository(temp.Database);
        var writer = new CatalogWriter(temp.Database);
        var canonical = await writer.EnsureSourceAsync(
            new CatalogSourceDescriptor("Portal", StalkerSources.Kind, PortalUrl, PortalUrl), ct);
        var legacy = await writer.EnsureSourceAsync(
            new CatalogSourceDescriptor("Portal VOD", "vod-stalker", PortalUrl, PortalUrl), ct);

        var legacyKey = new VodKey(legacy.Id, "m:1");
        var vodWriter = new SqliteVodWriter(temp.Database);
        await vodWriter.UpsertSourceAsync(
            legacy.Id,
            "Portal",
            [new VodTitle(legacyKey, VodKind.Movie, "Old Film", "Movies", "stalkervod:old")],
            [],
            ct);
        var store = new SqliteVodLibraryStore(temp.Database);
        await store.SetFavoriteAsync(1, VodKind.Movie, legacyKey.Value, true, ct);
        await store.SaveProgressAsync(
            new VodProgress(1, legacyKey.Value, 5_000, 10_000, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ct);

        using var vodSource = new FakeVodSource(PortalUrl, new VodCatalogBatch(
            [new VodTitle(new VodKey(0, "m:1"), VodKind.Movie, "Film", "Movies", "stalkervod:cmd")],
            []));
        await new StalkerVodImporter(temp.Database, vodSource, sources)
            .ImportAsync(new VodImportRequest("Portal", VodKind.Movie, true), ct);

        var source = Assert.Single(await sources.ListAsync(ct));
        Assert.Equal(canonical.Id, source.Id);
        Assert.Equal("stalker", source.Kind);

        var titles = await new SqliteVodQuery(temp.Database)
            .ListAsync(new VodFilter(VodKind.Movie), ct);
        var title = Assert.Single(titles);
        Assert.Equal(canonical.Id, title.Key.SourceId);
        Assert.Equal("Film", title.Name);

        var unifiedKey = new VodKey(canonical.Id, "m:1").Value;
        Assert.Contains(unifiedKey, await store.ListFavoritesAsync(1, VodKind.Movie, ct));
        Assert.NotNull(await store.GetProgressAsync(1, unifiedKey, ct));
    }

    [Fact]
    public async Task Repair_PromotesLegacySourceWhenNoChannelSourceExists()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var sources = new SqliteSourceRepository(temp.Database);
        var legacy = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Portal", "vod-stalker-movie", PortalUrl, PortalUrl), ct);
        var key = new VodKey(legacy.Id, "m:1");
        await new SqliteVodWriter(temp.Database).UpsertSourceAsync(
            legacy.Id,
            "Portal",
            [new VodTitle(key, VodKind.Movie, "Film", "Movies", "stalkervod:cmd")],
            [],
            ct);

        await StalkerSources.RepairAsync(temp.Database, sources, ct);

        var source = Assert.Single(await sources.ListAsync(ct));
        Assert.Equal(legacy.Id, source.Id);
        Assert.Equal("stalker", source.Kind);
        Assert.Equal(
            "Film",
            Assert.Single(await new SqliteVodQuery(temp.Database)
                .ListAsync(new VodFilter(VodKind.Movie), ct)).Name);
    }

    private sealed class FakeVodSource(string portalUrl, VodCatalogBatch batch) : IStalkerVodSource
    {
        public string PortalUrl => portalUrl;

        public Task<VodCatalogBatch> ListAsync(VodKind kind, CancellationToken ct = default) =>
            Task.FromResult(batch);

        public Task<VodCatalogBatch> ListAllAsync(
            CancellationToken ct = default,
            IProgress<PlaylistImportProgress>? progress = null) =>
            Task.FromResult(batch);

        public Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(
            string nativeId,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<VodEpisode>>([]);

        public Task<string> ResolveStreamUrlAsync(string cmd, CancellationToken ct = default) =>
            Task.FromResult("http://cdn/" + cmd);

        public void Dispose()
        {
        }
    }
}
