using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class VodWriterResyncTests
{
    [Fact]
    public async Task UpsertSource_KeepsStableIdsAndPrunesVanishedTitles()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Provider", "vod-test", null), ct);
        var sourceId = source.Id;
        var writer = new SqliteVodWriter(temp.Database);

        var first = Title(sourceId, "m:a", "First");
        var second = Title(sourceId, "m:b", "Second");
        await writer.ReplaceSourceAsync(sourceId, "Provider", [first, second], [], ct);

        var updated = first with { Name = "First (new)" };
        var added = Title(sourceId, "m:c", "Third");
        await writer.UpsertSourceAsync(sourceId, "Provider", [updated, added], [], ct);

        var titles = await new SqliteVodQuery(temp.Database)
            .ListAsync(new VodFilter(VodKind.Movie, Limit: 240), ct);
        Assert.Equal(2, titles.Count);
        Assert.Contains(titles, title => title.Key.NativeId == "m:a" && title.Name == "First (new)");
        Assert.Contains(titles, title => title.Key.NativeId == "m:c");
        Assert.DoesNotContain(titles, title => title.Key.NativeId == "m:b");
    }

    [Fact]
    public async Task UpsertSource_PrunesOnlyMediaTypesPresentInImport()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Provider", "vod-test", null), ct);
        var writer = new SqliteVodWriter(temp.Database);

        var movie = Title(source.Id, "m:a", "Old Movie");
        var series = new VodTitle(new VodKey(source.Id, "s:old"), VodKind.Series,
            "Old Show", "Series", string.Empty);
        var episode = new VodEpisode("e:1", series.Key, 1, 1, "Pilot", "https://host/e1.mp4");
        await writer.ReplaceSourceAsync(source.Id, "Provider", [movie, series], [episode], ct);

        // Movies only: series and its episodes must survive, as in the mobile sync.
        await writer.UpsertSourceAsync(
            source.Id, "Provider", [Title(source.Id, "m:b", "New Movie")], [], ct);

        var query = new SqliteVodQuery(temp.Database);
        var movies = await query.ListAsync(new VodFilter(VodKind.Movie), ct);
        var seriesList = await query.ListAsync(new VodFilter(VodKind.Series), ct);
        var episodes = await query.ListEpisodesAsync(series.Key, ct);

        Assert.Equal("New Movie", Assert.Single(movies).Name);
        Assert.Equal("Old Show", Assert.Single(seriesList).Name);
        Assert.Single(episodes);
    }

    [Fact]
    public async Task UpsertEpisodes_AddsEpisodesToAnImportedSeries()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Provider", "vod-test", null), ct);
        var writer = new SqliteVodWriter(temp.Database);
        var series = new VodTitle(new VodKey(source.Id, "s:show"), VodKind.Series,
            "Show", "Series", string.Empty);
        await writer.ReplaceSourceAsync(source.Id, "Provider", [series], [], ct);

        await writer.UpsertEpisodesAsync(source.Id,
            [new VodEpisode("e:1", series.Key, 1, 1, "Pilot", "https://host/e1.mp4")], ct);

        var episodes = await new SqliteVodQuery(temp.Database).ListEpisodesAsync(series.Key, ct);
        Assert.Single(episodes);
    }

    private static VodTitle Title(long sourceId, string nativeId, string name) =>
        new(new VodKey(sourceId, nativeId), VodKind.Movie, name, "Movies",
            "https://host/" + nativeId + ".mp4");
}
