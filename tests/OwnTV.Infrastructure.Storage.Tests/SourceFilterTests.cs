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

    private const string OtherPlaylist = """
        #EXTM3U
        #EXTINF:-1 tvg-id="movies" group-title="Adultos Premium",Filme
        http://ts/movies
        #EXTINF:-1 tvg-id="kids" group-title="Infantil",Crianças
        http://ts/kids
        """;

    [Fact]
    public async Task CategoryRegexKeepsOnlyMatchingCategoriesChannelsAndEpgKeys()
    {
        using var temp = await TempDatabase.CreateAsync();
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(Playlist));
        var result = await new M3uPlaylistImporter(temp.Database).ImportAsync(
            new PlaylistImportRequest("Teste", Content: content),
            ct: CancellationToken.None);

        var categories = new SqliteCategoryQuery(temp.Database);
        var channels = new SqliteChannelQuery(temp.Database);
        var filterStore = new SqliteSourceFilterStore(temp.Database);

        Assert.Equal(3, (await categories.ListAsync(null, CancellationToken.None)).Count);

        await filterStore.SaveAsync(
            new SourceFilterPreferences(CategoryRegex: "(?i)adult"),
            CancellationToken.None);

        var visibleCategories = await categories.ListAsync(null, CancellationToken.None);
        Assert.Single(visibleCategories);
        Assert.Equal("Adultos", visibleCategories[0].Name);
        Assert.Equal(3, (await categories.ListAllAsync(result.SourceId, CancellationToken.None)).Count);

        var names = new List<string>();
        await foreach (var channel in channels.StreamAsync(
                           new ChannelFilter(null, null, null, PageSize: 100),
                           CancellationToken.None))
        {
            names.Add(channel.Name);
        }

        Assert.Single(names);
        Assert.Contains("Adulto", names);
        Assert.DoesNotContain("Notícias", names);
        Assert.DoesNotContain("Desporto", names);

        var keys = await channels.ListEpgKeysAsync(CancellationToken.None);
        Assert.Single(keys);
        Assert.Contains("adult", keys);
        Assert.DoesNotContain("news", keys);
        Assert.DoesNotContain("sports", keys);

        await filterStore.SaveAsync(
            new SourceFilterPreferences(CategoryRegex: "(?i)adult", ShowHiddenCategories: true),
            CancellationToken.None);
        Assert.Equal(3, (await categories.ListAsync(null, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task CategoryRegexAppliesToEveryProvider()
    {
        using var temp = await TempDatabase.CreateAsync();
        var importer = new M3uPlaylistImporter(temp.Database);
        using var first = new MemoryStream(Encoding.UTF8.GetBytes(Playlist));
        using var second = new MemoryStream(Encoding.UTF8.GetBytes(OtherPlaylist));
        await importer.ImportAsync(
            new PlaylistImportRequest("Fonte A", Content: first),
            ct: CancellationToken.None);
        await importer.ImportAsync(
            new PlaylistImportRequest("Fonte B", Content: second),
            ct: CancellationToken.None);

        var filterStore = new SqliteSourceFilterStore(temp.Database);
        await filterStore.SaveAsync(
            new SourceFilterPreferences(CategoryRegex: "(?i)adult"),
            CancellationToken.None);

        var names = new List<string>();
        await foreach (var channel in new SqliteChannelQuery(temp.Database).StreamAsync(
                           new ChannelFilter(null, null, null, PageSize: 100),
                           CancellationToken.None))
        {
            names.Add(channel.Name);
        }

        Assert.Contains("Adulto", names);
        Assert.Contains("Filme", names);
        Assert.DoesNotContain("Notícias", names);
        Assert.DoesNotContain("Crianças", names);
    }

    [Fact]
    public async Task EmptyRegexKeepsEveryCategory()
    {
        using var temp = await TempDatabase.CreateAsync();
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(Playlist));
        await new M3uPlaylistImporter(temp.Database).ImportAsync(
            new PlaylistImportRequest("Teste", Content: content),
            ct: CancellationToken.None);

        var filterStore = new SqliteSourceFilterStore(temp.Database);
        await filterStore.SaveAsync(
            new SourceFilterPreferences(CategoryRegex: string.Empty),
            CancellationToken.None);

        Assert.Equal(
            3,
            (await new SqliteCategoryQuery(temp.Database).ListAsync(null, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task M3uImportPersistsOrigin()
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
        }
        finally
        {
            File.Delete(path);
        }
    }
}
