using System.Text;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class SourceFilterTests
{
    private const string Playlist = """
        #EXTM3U
        #EXTINF:-1 tvg-id="news" group-title="News",Notícias
        http://ts/news
        #EXTINF:-1 tvg-id="adult" group-title="Adultos",Adulto
        http://ts/adult
        #EXTINF:-1 tvg-id="sports" group-title="Desporto",Desporto
        http://ts/sports
        """;

    [Fact]
    public async Task CategoryRegexHidesCategoriesChannelsAndEpgKeys()
    {
        using var temp = await TempDatabase.CreateAsync();
        var importer = new M3uPlaylistImporter(temp.Database);
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(Playlist));
        var result = await importer.ImportAsync(
            new PlaylistImportRequest("Teste", Content: content),
            ct: CancellationToken.None);

        var sources = new SqliteSourceRepository(temp.Database);
        var categories = new SqliteCategoryQuery(temp.Database);
        var channels = new SqliteChannelQuery(temp.Database);
        var filterStore = new SqliteSourceFilterStore(temp.Database);

        Assert.Equal(3, (await categories.ListAsync(null, CancellationToken.None)).Count);

        await sources.SetCategoryRegexAsync(result.SourceId, "(?i)adult", CancellationToken.None);

        var visibleCategories = await categories.ListAsync(null, CancellationToken.None);
        Assert.Equal(2, visibleCategories.Count);
        Assert.DoesNotContain(visibleCategories, category => category.Name == "Adultos");
        Assert.Equal(3, (await categories.ListAllAsync(result.SourceId, CancellationToken.None)).Count);

        var names = new List<string>();
        await foreach (var channel in channels.StreamAsync(
                           new ChannelFilter(null, null, null, PageSize: 100),
                           CancellationToken.None))
        {
            names.Add(channel.Name);
        }

        Assert.Equal(2, names.Count);
        Assert.DoesNotContain("Adulto", names);

        var keys = await channels.ListEpgKeysAsync(CancellationToken.None);
        Assert.Equal(2, keys.Count);
        Assert.DoesNotContain("adult", keys);
        Assert.Contains("news", keys);

        await filterStore.SaveAsync(
            new SourceFilterPreferences(ShowHiddenCategories: true),
            CancellationToken.None);
        Assert.Equal(3, (await categories.ListAsync(null, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task M3uImportPersistsOriginAndCategoryRegex()
    {
        var path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"owntv-{Guid.NewGuid():N}.m3u8");
        File.WriteAllText(path, Playlist);
        try
        {
            using var temp = await TempDatabase.CreateAsync();
            var sources = new SqliteSourceRepository(temp.Database);
            var result = await new M3uPlaylistImporter(temp.Database).ImportAsync(
                new PlaylistImportRequest("Teste", FilePath: path),
                ct: CancellationToken.None);

            var source = await sources.GetAsync(result.SourceId, CancellationToken.None);
            Assert.Equal(path, source!.ImportOrigin);

            await sources.SetCategoryRegexAsync(result.SourceId, "adult", CancellationToken.None);
            source = await sources.GetAsync(result.SourceId, CancellationToken.None);
            Assert.Equal("adult", source!.CategoryRegex);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
