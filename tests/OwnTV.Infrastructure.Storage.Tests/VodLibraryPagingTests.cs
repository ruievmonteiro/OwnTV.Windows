using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class VodLibraryPagingTests
{
    [Fact]
    public async Task LoadPageAsync_UsesOffsetAndLimitWithoutReloadingCategories()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new MobileCatalogSource(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Provider", "m3u", null), ct);
        await new MobileVodWriter(temp.Database).ReplaceSourceAsync(
            source.Id,
            "Provider",
            Enumerable.Range(0, 5).Select(i => new VodTitle(
                new VodKey(source.Id, $"m:{i}"), VodKind.Movie, $"Movie {i}", "Drama", "http://example.test")).ToArray(),
            [],
            ct);

        var query = new CountingQuery(new MobileVodQuery(temp.Database));
        var library = new VodLibraryService(query, new MobileVodLibraryStore(temp.Database));

        var first = await library.LoadPageAsync(
            VodKind.Movie, VodCategoryKeys.All, string.Empty, VodSort.Name, 0, 2, ct);
        var second = await library.LoadPageAsync(
            VodKind.Movie, VodCategoryKeys.All, string.Empty, VodSort.Name, 2, 2, ct);

        Assert.Equal(2, first.Titles.Count);
        Assert.Equal(2, second.Titles.Count);
        Assert.Empty(first.Titles.Select(t => t.Key.Value).Intersect(second.Titles.Select(t => t.Key.Value)));
        Assert.Equal(5, first.Total);
        Assert.Equal(5, second.Total);
        Assert.NotEmpty(first.Categories);
        Assert.Empty(second.Categories);
        Assert.Equal(1, query.CategoryCalls);
    }

    private sealed class CountingQuery(IVodQuery inner) : IVodQuery
    {
        public int CategoryCalls { get; private set; }

        public Task<IReadOnlyList<VodCategoryInfo>> ListCategoriesAsync(
            VodKind kind, bool kidsOnly = false, CancellationToken ct = default)
        {
            CategoryCalls++;
            return inner.ListCategoriesAsync(kind, kidsOnly, ct);
        }

        public Task<IReadOnlyList<VodTitle>> ListAsync(VodFilter filter, CancellationToken ct = default) =>
            inner.ListAsync(filter, ct);

        public Task<int> CountAsync(
            VodKind kind, string category, string search, bool kidsOnly = false, CancellationToken ct = default) =>
            inner.CountAsync(kind, category, search, kidsOnly, ct);

        public Task<VodFilterCounts> CountMatchingCategoriesAsync(string? pattern, CancellationToken ct = default) =>
            inner.CountMatchingCategoriesAsync(pattern, ct);

        public Task<VodTitle?> GetAsync(VodKey key, CancellationToken ct = default) => inner.GetAsync(key, ct);

        public Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(VodKey seriesKey, CancellationToken ct = default) =>
            inner.ListEpisodesAsync(seriesKey, ct);

        public Task<long> GetEpisodesSyncedAtAsync(VodKey seriesKey, CancellationToken ct = default) =>
            inner.GetEpisodesSyncedAtAsync(seriesKey, ct);

        public Task<VodEpisode?> GetEpisodeAsync(string nativeId, CancellationToken ct = default) =>
            inner.GetEpisodeAsync(nativeId, ct);
    }
}
