using System.Text;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class PlaylistEditAndPruneTests
{
    [Fact]
    public async Task Resync_KeepsMissingChannelsUnlessCleanResyncIsRequested()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var importer = new M3uPlaylistImporter(temp.Database);

        var imported = await importer.ImportAllAsync(Playlist("""
            #EXTM3U
            #EXTINF:-1 tvg-id="a",Canal A
            https://stream.example/a.m3u8
            #EXTINF:-1 tvg-id="b",Canal B
            https://stream.example/b.m3u8
            """), ct: ct);

        await importer.ImportAllAsync(Playlist("""
            #EXTM3U
            #EXTINF:-1 tvg-id="a",Canal A
            https://stream.example/a.m3u8
            """, replaceChannels: false), ct: ct);
        Assert.Equal(2, await ChannelCountAsync(temp, imported.Channels.SourceId, ct));

        await importer.ImportAllAsync(Playlist("""
            #EXTM3U
            #EXTINF:-1 tvg-id="a",Canal A
            https://stream.example/a.m3u8
            """, replaceChannels: true), ct: ct);
        Assert.Equal(1, await ChannelCountAsync(temp, imported.Channels.SourceId, ct));
    }

    [Fact]
    public async Task VodUpsert_PrunesMissingTitlesOnlyWhenRequested()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Provider", "vod-test", null), ct);
        var writer = new SqliteVodWriter(temp.Database);
        var first = Title(source.Id, "m:1");
        var second = Title(source.Id, "m:2");

        await writer.UpsertSourceAsync(source.Id, "Provider", [first, second], [], ct);
        Assert.Equal(2, await VodCountAsync(temp, source.Id, ct));

        await writer.UpsertSourceAsync(source.Id, "Provider", [first], [], ct, prune: false);
        Assert.Equal(2, await VodCountAsync(temp, source.Id, ct));

        await writer.UpsertSourceAsync(source.Id, "Provider", [first], [], ct, prune: true);
        Assert.Equal(1, await VodCountAsync(temp, source.Id, ct));
    }

    [Fact]
    public async Task UpdateSourceAsync_RoundTripsNameUrlAndOrigin()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var repository = new SqliteSourceRepository(temp.Database);
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Old", "m3u", null, "C:\\playlists\\old.m3u"), ct);

        await repository.UpdateSourceAsync(
            source.Id, "New", "https://host/new.m3u", "https://host/new.m3u", ct);

        var edited = await repository.GetAsync(source.Id, ct);
        Assert.NotNull(edited);
        Assert.Equal("New", edited.Name);
        Assert.Equal("https://host/new.m3u", edited.Url);
        Assert.Equal("https://host/new.m3u", edited.ImportOrigin);

        await repository.UpdateSourceAsync(source.Id, "New", " ", "https://host/new.m3u", ct);
        edited = await repository.GetAsync(source.Id, ct);
        Assert.NotNull(edited);
        Assert.Null(edited.Url);
        Assert.Equal("https://host/new.m3u", edited.ImportOrigin);
    }

    [Fact]
    public async Task Import_PersistsM3uProviderOptions()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var result = await new M3uPlaylistImporter(temp.Database).ImportAllAsync(
            Playlist("""
                #EXTM3U
                #EXTINF:-1,Canal
                https://stream.example/canal.m3u8
                """) with
            {
                UserAgent = "OwnTV-Test/1.0",
                Referer = "https://ref.example/",
                CatchupPreferHls = true,
            },
            ct: ct);

        var source = await new SqliteSourceRepository(temp.Database).GetAsync(result.Channels.SourceId, ct);
        Assert.NotNull(source);
        Assert.Equal("OwnTV-Test/1.0", source.UserAgent);
        Assert.Equal("https://ref.example/", source.Referer);
        Assert.True(source.CatchupPreferHls);
    }

    [Fact]
    public async Task Resync_PreservesM3uProviderOptions()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var importer = new M3uPlaylistImporter(temp.Database);
        var first = await importer.ImportAllAsync(
            Playlist("""
                #EXTM3U
                #EXTINF:-1,Canal
                https://stream.example/canal.m3u8
                """) with
            {
                UserAgent = "First/1.0",
                Referer = "https://first.example/",
                CatchupPreferHls = true,
            },
            ct: ct);

        await importer.ImportAllAsync(
            Playlist("""
                #EXTM3U
                #EXTINF:-1,Canal
                https://stream.example/canal.m3u8
                """) with
            {
                UserAgent = "Second/2.0",
                Referer = "https://second.example/",
                CatchupPreferHls = false,
            },
            ct: ct);

        var source = await new SqliteSourceRepository(temp.Database).GetAsync(first.Channels.SourceId, ct);
        Assert.NotNull(source);
        Assert.Equal("First/1.0", source.UserAgent);
        Assert.Equal("https://first.example/", source.Referer);
        Assert.True(source.CatchupPreferHls);
    }

    private static PlaylistImportRequest Playlist(string content, bool replaceChannels = true) =>
        new("Provider", Kind: "m3u", Content: new MemoryStream(Encoding.UTF8.GetBytes(content)),
            ReplaceExistingChannels: replaceChannels);

    private static VodTitle Title(long sourceId, string nativeId) =>
        new(new VodKey(sourceId, nativeId), VodKind.Movie, "Film", "Movies",
            "https://host/" + nativeId + ".mp4");

    private static async Task<int> ChannelCountAsync(
        TempDatabase temp, long sourceId, CancellationToken ct)
    {
        var counts = await new SqliteCatalogStats(temp.Database).GetSourceCountsAsync(ct);
        return Assert.Single(counts, count => count.SourceId == sourceId).Channels;
    }

    private static async Task<int> VodCountAsync(
        TempDatabase temp, long sourceId, CancellationToken ct)
    {
        var counts = await new SqliteCatalogStats(temp.Database).GetSourceCountsAsync(ct);
        var row = Assert.Single(counts, count => count.SourceId == sourceId);
        return row.Movies + row.Series;
    }
}
