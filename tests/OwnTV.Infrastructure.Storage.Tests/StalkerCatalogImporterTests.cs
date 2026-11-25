using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class StalkerCatalogImporterTests
{
    [Fact]
    public async Task Importer_UsesEpgKeyAndStableStreamReference()
    {
        using var temp = await TempDatabase.CreateAsync();
        using var portal = new FakePortal(
            "http://portal",
            [
                new StalkerChannel("chan1", "news", "Notícias", "News", null, false,
                    "ffmpeg http://localhost/ch/chan1_"),
                new StalkerChannel("radio1", "radio1", "Rádio", "Radio", null, true,
                    "ffmpeg http://localhost/ch/radio1_")
            ]);

        var importer = new StalkerCatalogImporter(temp.Database, portal);
        var result = await importer.ImportAsync(
            new StalkerImportRequest("Stalker"),
            CancellationToken.None);

        Assert.Equal(2, result.Channels);

        var query = new SqliteChannelQuery(temp.Database);
        var seen = new List<(string Name, string NativeId, string StreamUrl)>();
        await foreach (var channel in query.StreamAsync(
                           new ChannelFilter(null, null, null, 100),
                           CancellationToken.None))
        {
            seen.Add((channel.Name, channel.Id.NativeId, channel.StreamUrl));
        }

        var news = Assert.Single(seen, item => item.Name == "Notícias");
        Assert.StartsWith("news#", news.NativeId);
        Assert.Equal("stalker:chan1\nffmpeg http://localhost/ch/chan1_", news.StreamUrl);

        var radio = Assert.Single(seen, item => item.Name == "Rádio");
        Assert.StartsWith("radio1#", radio.NativeId);

        var keys = await query.ListEpgKeysAsync(CancellationToken.None);
        Assert.Contains("news", keys);
        Assert.DoesNotContain("chan1", keys);

        var sources = new SqliteSourceRepository(temp.Database);
        var source = Assert.Single(
            await sources.ListAsync(CancellationToken.None),
            item => item.Kind == "stalker");
        Assert.Equal("http://portal", source.Url);
    }

    [Fact]
    public async Task Importer_PreservesPortalChannelOrder()
    {
        using var temp = await TempDatabase.CreateAsync();
        using var portal = new FakePortal(
            "http://portal",
            [
                new StalkerChannel("3", "zulu", "Zulu", "News", null, false),
                new StalkerChannel("1", "alfa", "Alfa", "News", null, false),
                new StalkerChannel("2", "miami", "Miami", "News", null, false)
            ]);

        var importer = new StalkerCatalogImporter(temp.Database, portal);
        await importer.ImportAsync(new StalkerImportRequest("Stalker"), CancellationToken.None);

        var names = new List<string>();
        await foreach (var channel in new SqliteChannelQuery(temp.Database).StreamAsync(
                           new ChannelFilter(null, null, null, 100), CancellationToken.None))
        {
            names.Add(channel.Name);
        }

        Assert.Equal(new[] { "Zulu", "Alfa", "Miami" }, names);
    }

    [Fact]
    public async Task Importer_ResolvesRelativePortalLogos()
    {
        using var temp = await TempDatabase.CreateAsync();
        using var portal = new FakePortal(
            "http://portal/stalker_portal",
            [new StalkerChannel("chan1", "news", "Notícias", "News",
                "/stalker_portal/misc/logos/news.png", false)]);

        var importer = new StalkerCatalogImporter(temp.Database, portal);
        await importer.ImportAsync(new StalkerImportRequest("Stalker"), CancellationToken.None);

        var query = new SqliteChannelQuery(temp.Database);
        var channels = new List<Channel>();
        await foreach (var channel in query.StreamAsync(
                           new ChannelFilter(null, null, null, 100), CancellationToken.None))
        {
            channels.Add(channel);
        }

        Assert.Equal(
            "http://portal/stalker_portal/misc/logos/news.png",
            Assert.Single(channels).LogoUrl);
    }

    [Fact]
    public async Task ClearAsync_RemovesAllCatalogRows()
    {
        using var temp = await TempDatabase.CreateAsync();
        using var portal = new FakePortal(
            "http://portal",
            [new StalkerChannel("chan1", "news", "Notícias", "News", null, false)]);
        var importer = new StalkerCatalogImporter(temp.Database, portal);
        await importer.ImportAsync(new StalkerImportRequest("Stalker"), CancellationToken.None);

        var removed = await new CatalogWriter(temp.Database).ClearAsync(CancellationToken.None);
        var counts = await new SqliteCatalogStats(temp.Database)
            .GetCountsAsync(CancellationToken.None);

        Assert.Equal(1, removed);
        Assert.Equal(0, counts.Sources);
        Assert.Equal(0, counts.Categories);
        Assert.Equal(0, counts.Channels);
    }

    private sealed class FakePortal(string portalUrl, IReadOnlyList<StalkerChannel> channels)
        : IStalkerPortalSource
    {
        public string PortalUrl => portalUrl;

        public Task<IReadOnlyList<StalkerChannel>> ListChannelsAsync(CancellationToken ct = default) =>
            Task.FromResult(channels);

        public Task<string> ResolveStreamUrlAsync(
            string channelId,
            string cmd,
            CancellationToken ct = default) =>
            Task.FromResult("http://cdn/" + channelId);

        public void Dispose()
        {
        }
    }
}
