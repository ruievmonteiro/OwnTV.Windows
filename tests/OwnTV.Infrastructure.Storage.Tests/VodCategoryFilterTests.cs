using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class VodCategoryFilterTests
{
    [Fact]
    public async Task Regex_HidesVodCategoriesWithoutDeletingTitles()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await SeedAsync(temp, ct);
        var store = new SqliteSourceFilterStore(temp.Database);
        await store.SaveAsync(new SourceFilterPreferences(@"\bAction\b"), ct);

        var query = new SqliteVodQuery(temp.Database);
        var titles = await query.ListAsync(new VodFilter(VodKind.Movie, Limit: 100), ct);
        var categories = await query.ListCategoriesAsync(VodKind.Movie, ct);
        var count = await query.CountAsync(VodKind.Movie, string.Empty, string.Empty, ct);

        Assert.Equal("Keep", Assert.Single(titles).Name);
        Assert.Equal("Action", Assert.Single(categories).Name);
        Assert.Equal(1, count);

        await store.SaveAsync(new SourceFilterPreferences(), ct);
        Assert.Equal(2, (await query.ListAsync(new VodFilter(VodKind.Movie, Limit: 100), ct)).Count);
    }

    [Fact]
    public async Task ShowHiddenCategories_DisablesVodRegex()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await SeedAsync(temp, ct);
        await new SqliteSourceFilterStore(temp.Database).SaveAsync(
            new SourceFilterPreferences(@"\bAction\b", ShowHiddenCategories: true), ct);

        var titles = await new SqliteVodQuery(temp.Database)
            .ListAsync(new VodFilter(VodKind.Movie, Limit: 100), ct);

        Assert.Equal(2, titles.Count);
    }

    [Fact]
    public async Task InvalidRegex_DoesNotFilterVod()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await SeedAsync(temp, ct);
        await new SqliteSourceFilterStore(temp.Database).SaveAsync(
            new SourceFilterPreferences("["), ct);

        var titles = await new SqliteVodQuery(temp.Database)
            .ListAsync(new VodFilter(VodKind.Movie, Limit: 100), ct);

        Assert.Equal(2, titles.Count);
    }

    [Fact]
    public async Task CountMatchingCategories_PreviewsVodCountsForTypedRegex()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await SeedAsync(temp, ct);
        var query = new SqliteVodQuery(temp.Database);

        Assert.Equal(new VodFilterCounts(1, 1),
            await query.CountMatchingCategoriesAsync(@"\bAction\b", ct));
        Assert.Equal(new VodFilterCounts(2, 2),
            await query.CountMatchingCategoriesAsync(null, ct));
        Assert.Equal(new VodFilterCounts(2, 2),
            await query.CountMatchingCategoriesAsync("[", ct));
    }

    private static async Task SeedAsync(TempDatabase temp, CancellationToken ct)
    {
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Provider", "vod-test", null), ct);
        await new SqliteVodWriter(temp.Database).ReplaceSourceAsync(
            source.Id,
            "Provider",
            [
                new VodTitle(new VodKey(source.Id, "m:a"), VodKind.Movie, "Keep", "Action", string.Empty),
                new VodTitle(new VodKey(source.Id, "m:b"), VodKind.Movie, "Hide", "Kids", string.Empty)
            ],
            [],
            ct);
    }
}
