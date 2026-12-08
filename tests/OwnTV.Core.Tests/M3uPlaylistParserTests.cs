using System.Text;
using OwnTV.Infrastructure.Catalog;

namespace OwnTV.Core.Tests;

public sealed class M3uPlaylistParserTests
{
    private const string Sample = """
        #EXTM3U
        #EXTINF:-1 tvg-id="rtp1.pt" tvg-name="RTP 1" tvg-logo="https://logos/rtp1.png" group-title="Portugal",RTP 1 HD
        #EXTVLCOPT:http-user-agent=Mozilla/5.0
        https://stream.example/rtp1/index.m3u8
        #EXTINF:-1 group-title="Rádio, Nacional",Antena 1
        https://stream.example/antena1.mp3
        #EXTINF:-1,No Attributes
        https://stream.example/plain.ts
        """;

    [Fact]
    public async Task ParsesAttributesAndUrls()
    {
        var entries = await ParseAsync(Sample, Ct);

        Assert.Equal(3, entries.Count);
        Assert.Equal("RTP 1 HD", entries[0].Name);
        Assert.Equal("rtp1.pt", entries[0].TvgId);
        Assert.Equal("https://logos/rtp1.png", entries[0].LogoUrl);
        Assert.Equal("Portugal", entries[0].GroupTitle);
        Assert.Equal("https://stream.example/rtp1/index.m3u8", entries[0].Url);
        Assert.False(entries[0].IsRadio);

        Assert.Equal("Rádio, Nacional", entries[1].GroupTitle);
        Assert.True(entries[1].IsRadio);

        Assert.Equal("No Attributes", entries[2].Name);
        Assert.Null(entries[2].TvgId);
        Assert.Null(entries[2].GroupTitle);
        Assert.False(entries[2].IsRadio);
    }

    [Fact]
    public async Task HandlesBomCrLfAndExtGrp()
    {
        var text = "#EXTM3U\r\n#EXTINF:-1,Teste\r\n#EXTGRP:Filmes\r\nhttps://stream.example/a.m3u8\r\n";
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(text)).ToArray();

        using var stream = new MemoryStream(bytes);
        var entries = new List<M3uEntry>();
        await foreach (var entry in M3uPlaylistParser.ParseAsync(stream, Ct))
        {
            entries.Add(entry);
        }

        var single = Assert.Single(entries);
        Assert.Equal("Filmes", single.GroupTitle);
        Assert.Equal("https://stream.example/a.m3u8", single.Url);
    }

    [Fact]
    public async Task SkipsOrphansAndUnknownDirectives()
    {
        const string text = """
            #EXTM3U
            #KODIPROP:inputstream.adaptive.license_type=clearkey
            https://stream.example/orphan.ts
            #EXTINF:-1,Sem Url
            #EXTINF:-1,Com Url
            https://stream.example/ok.m3u8
            """;

        var entries = await ParseAsync(text, Ct);

        var single = Assert.Single(entries);
        Assert.Equal("Com Url", single.Name);
    }

    [Fact]
    public async Task FallsBackToTvgNameAndUrlTail()
    {
        const string text = """
            #EXTINF:-1 tvg-name="Fallback",
            https://stream.example/path/segment.ts
            """;

        var entries = await ParseAsync(text, Ct);

        var single = Assert.Single(entries);
        Assert.Equal("Fallback", single.Name);
    }

    [Fact]
    public async Task EmptyPlaylistYieldsNothing()
    {
        var entries = await ParseAsync("#EXTM3U\n\n", Ct);
        Assert.Empty(entries);
    }

    [Fact]
    public async Task ReportsUrlTvgFromHeader()
    {
        var header = await ParseHeaderAsync(
            "#EXTM3U url-tvg=\"https://epg.example/a.xml, https://epg.example/b.xml\"");

        Assert.Equal("https://epg.example/a.xml, https://epg.example/b.xml", header);
    }

    [Fact]
    public async Task ReportsXTvgUrlAsHeaderFallback()
    {
        var header = await ParseHeaderAsync("#EXTM3U x-tvg-url=\"https://epg.example/c.xml\"");

        Assert.Equal("https://epg.example/c.xml", header);
    }

    [Fact]
    public async Task HeaderWithoutGuideUrlIsNotReported()
    {
        Assert.Null(await ParseHeaderAsync("#EXTM3U"));
        Assert.Null(await ParseHeaderAsync("#EXTM3U url-tvg=\"\""));
    }

    private static async Task<string?> ParseHeaderAsync(string text)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        M3uHeader? header = null;
        await foreach (var _ in M3uPlaylistParser.ParseAsync(stream, Ct, value => header = value))
        {
        }

        return header?.UrlTvg;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<List<M3uEntry>> ParseAsync(string text, CancellationToken ct)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        var entries = new List<M3uEntry>();
        await foreach (var entry in M3uPlaylistParser.ParseAsync(stream, ct))
        {
            entries.Add(entry);
        }

        return entries;
    }
}
