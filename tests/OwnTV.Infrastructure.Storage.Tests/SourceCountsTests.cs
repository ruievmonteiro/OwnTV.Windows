using System.Text;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class SourceCountsTests
{
    [Fact]
    public async Task SourceCounts_GroupChannelsMoviesAndSeriesBySource()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;

        var imported = await new M3uPlaylistImporter(temp.Database).ImportAsync(
            new PlaylistImportRequest(
                "First",
                Content: new MemoryStream(Encoding.UTF8.GetBytes("""
                    #EXTM3U
                    #EXTINF:-1,Canal A
                    https://stream.example/a.m3u8
                    """))),
            ct: ct);
        var second = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Second", "stalker", null), ct);

        var vod = new SqliteVodWriter(temp.Database);
        await vod.ReplaceSourceAsync(imported.SourceId, "First",
        [
            new VodTitle(new VodKey(imported.SourceId, "m:1"), VodKind.Movie,
                "Movie", "Movies", "https://host/m1.mp4"),
            new VodTitle(new VodKey(imported.SourceId, "s:1"), VodKind.Series,
                "Series", "Series", "https://host/s1"),
        ], [], ct);

        var counts = await new SqliteCatalogStats(temp.Database).GetSourceCountsAsync(ct);

        Assert.Equal(2, counts.Count);
        var first = Assert.Single(counts, count => count.SourceId == imported.SourceId);
        Assert.Equal(new SourceCounts(imported.SourceId, 1, 1, 1), first);
        var other = Assert.Single(counts, count => count.SourceId == second.Id);
        Assert.Equal(new SourceCounts(second.Id, 0, 0, 0), other);
    }

    [Fact]
    public async Task SourceCounts_IgnoreLibraryVisibilityFilters()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Provider", "vod-test", null), ct);
        var seriesKey = new VodKey(source.Id, "s:1");

        await new SqliteVodWriter(temp.Database).ReplaceSourceAsync(source.Id, "Provider",
        [
            new VodTitle(new VodKey(source.Id, "m:1"), VodKind.Movie,
                "Movie", "Hidden", "https://host/m1.mp4"),
            new VodTitle(seriesKey, VodKind.Series,
                "Series", "Series", "https://host/s1"),
        ], [], ct);

        await new SqliteSourceFilterStore(temp.Database)
            .SaveAsync(new SourceFilterPreferences(@"\bSeries\b"), ct);

        // The playlist breakdown reports stored content: view filters stay reversible and do
        // not erase titles from the per-source counts.
        var counts = await new SqliteCatalogStats(temp.Database).GetSourceCountsAsync(ct);
        var row = Assert.Single(counts, count => count.SourceId == source.Id);
        Assert.Equal(new SourceCounts(source.Id, 0, 1, 1), row);

        await new SqliteVodLibraryStore(temp.Database)
            .SetHiddenAsync(1, seriesKey.Value, true, ct);

        counts = await new SqliteCatalogStats(temp.Database).GetSourceCountsAsync(ct);
        row = Assert.Single(counts, count => count.SourceId == source.Id);
        Assert.Equal(new SourceCounts(source.Id, 0, 1, 1), row);
    }
}
