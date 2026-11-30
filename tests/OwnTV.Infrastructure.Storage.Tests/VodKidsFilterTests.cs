using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class VodKidsFilterTests
{
    [Fact]
    public async Task KidsProfile_FiltersAdultCategoriesAtQueryLevel()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Portal", "stalker", null), ct);
        await new SqliteVodWriter(temp.Database).ReplaceSourceAsync(
            source.Id,
            "Portal",
            [
                new VodTitle(new VodKey(source.Id, "m:safe"), VodKind.Movie,
                    "Safe film", "Family", "https://host/safe.mp4"),
                new VodTitle(new VodKey(source.Id, "m:adult"), VodKind.Movie,
                    "Explicit film", "Adult", "https://host/adult.mp4"),
            ],
            [],
            ct);

        var library = new VodLibraryService(
            new SqliteVodQuery(temp.Database), new SqliteVodLibraryStore(temp.Database));
        var adult = await library.LoadAsync(VodKind.Movie, string.Empty, string.Empty, VodSort.Name, ct);
        Assert.Equal(2, adult.Titles.Count);
        Assert.Equal(2, adult.Total);

        library.KidsOnly = true;
        var kids = await library.LoadAsync(VodKind.Movie, string.Empty, string.Empty, VodSort.Name, ct);
        Assert.Equal("Safe film", Assert.Single(kids.Titles).Name);
        Assert.Equal(1, kids.Total);
        Assert.Equal("Family", Assert.Single(kids.Categories).Name);
        Assert.Null(await library.GetAsync(new VodKey(source.Id, "m:adult"), ct));
    }
}
