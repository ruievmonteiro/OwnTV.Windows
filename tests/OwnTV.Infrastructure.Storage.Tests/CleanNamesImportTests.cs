using System.Text;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class CleanNamesImportTests
{
    private const string Playlist = """
        #EXTM3U
        #EXTINF:-1 tvg-id="news.one",Promo | UK| News One HD
        https://stream.example/news.m3u8
        """;

    [Fact]
    public async Task ImportWithCleanupChangesDisplayNameButKeepsChannelIdentity()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var importer = new M3uPlaylistImporter(temp.Database);

        var raw = await importer.ImportAsync(Request(), ct: ct);
        var rawChannel = Assert.Single(await ChannelsAsync(temp.Database, raw.SourceId, ct));
        Assert.Equal("Promo | UK| News One HD", rawChannel.Name);

        var cleaned = await importer.ImportAsync(
            Request(new ChannelNameCleanupSettings(true, "Promo")), ct: ct);
        var cleanChannel = Assert.Single(await ChannelsAsync(temp.Database, cleaned.SourceId, ct));

        Assert.Equal("News One", cleanChannel.Name);
        Assert.Equal(rawChannel.Id, cleanChannel.Id);
    }

    private static PlaylistImportRequest Request(ChannelNameCleanupSettings? cleanup = null) =>
        new("Clean", Content: new MemoryStream(Encoding.UTF8.GetBytes(Playlist)), NameCleanup: cleanup);

    private static async Task<IReadOnlyList<Channel>> ChannelsAsync(
        StorageDatabase database,
        long sourceId,
        CancellationToken ct)
    {
        var channels = new List<Channel>();
        await foreach (var channel in new SqliteChannelQuery(database)
                           .StreamAsync(new ChannelFilter(sourceId, null, null), ct))
        {
            channels.Add(channel);
        }

        return channels;
    }
}
