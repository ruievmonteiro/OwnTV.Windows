using System.Net;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker.Tests;

public sealed class StalkerPortalSourceTests
{
    [Fact]
    public void Parser_ReadsPortalChannelList()
    {
        const string json = """
            {
              "js": {
                "total_items": 2,
                "data": [
                  { "id": "1", "name": "Canal A", "genres_str": "General",
                    "logo": "http://logo/a.png", "cmd": "ffmpeg http://localhost/ch/1_" },
                  { "id": "2", "name": "Rádio", "tv_genre_id": "22",
                    "xmltv_id": "radio", "is_radio": 1 }
                ]
              }
            }
            """;

        var channels = StalkerChannelParser.Parse(json);

        Assert.Equal(2, channels.Count);
        Assert.Equal("1", channels[0].Id);
        Assert.Equal("Canal A", channels[0].Name);
        Assert.Equal("General", channels[0].CategoryName);
        Assert.Equal("http://logo/a.png", channels[0].LogoUrl);
        Assert.Equal("ffmpeg http://localhost/ch/1_", channels[0].Cmd);
        Assert.Equal("radio", channels[1].EpgKey);
    }

    [Fact]
    public async Task ListChannelsAsync_UsesPortalGenresAsCategories()
    {
        var handler = new RecordingHandler(request =>
            request.RequestUri!.Query.Contains("action=get_genres")
                ? """
                  {"js":{"data":[{"id":"2","title":"Notícias"},{"id":"5","title":"Desporto"}]}}
                  """
                : """
                  {"js":{"data":[
                    {"id":"1","name":"Canal A","tv_genre_id":"2","cmd":"ffmpeg http://localhost/ch/1_"},
                    {"id":"2","name":"Canal B","tv_genre_id":"5","cmd":"ffmpeg http://localhost/ch/2_"}
                  ]}}
                  """);
        using var http = new HttpClient(handler);
        using var source = new StalkerPortalSource(
            new StalkerEpgOptions("http://portal", "token"), http);

        var channels = await source.ListChannelsAsync(CancellationToken.None);

        Assert.Equal(new[] { "Notícias", "Desporto" }, channels.Select(c => c.CategoryName).ToArray());
        Assert.Contains("action=get_genres", handler.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task ListChannelsAsync_FallsBackToGenresStringWhenGenresAreUnavailable()
    {
        var handler = new RecordingHandler(request =>
            request.RequestUri!.Query.Contains("action=get_genres")
                ? """{"js":{"data":[]}}"""
                : """
                  {"js":{"data":[{"id":"1","name":"Canal A","genres_str":"General","cmd":"http://ch/1_"}]}}
                  """);
        using var http = new HttpClient(handler);
        using var source = new StalkerPortalSource(
            new StalkerEpgOptions("http://portal", "token"), http);

        var channels = await source.ListChannelsAsync(CancellationToken.None);

        Assert.Equal("General", Assert.Single(channels).CategoryName);
    }

    [Fact]
    public void Parser_ResolvesCategoriesFromGenreMap()
    {
        const string json = """
            {"js":{"data":[
              {"id":"1","name":"A","tv_genre_id":"2","cmd":"x"},
              {"id":"2","name":"B","cat_id":[5,9],"cmd":"x"},
              {"id":"3","name":"C","genres_str":"General, Extra","cmd":"x"}
            ]}}
            """;
        var genres = StalkerChannelParser.ParseGenres(
            """{"js":{"data":[{"id":2,"title":"Notícias"},{"id":"5","title":"Desporto"}]}}""");

        var channels = StalkerChannelParser.Parse(json, null, genres);

        Assert.Equal("Notícias", channels[0].CategoryName);
        Assert.Equal("Desporto", channels[1].CategoryName);
        Assert.Equal("General", channels[2].CategoryName);
    }

    [Fact]
    public void BuildStreamUri_UsesLoadPhpAndEscapesCmd()
    {
        var uri = StalkerUris.BuildStreamUri("http://portal/c/", "ffmpeg http://localhost/ch/1_");

        Assert.Equal("http://portal", StalkerUris.BuildApiBase("http://portal/c/"));
        Assert.StartsWith("http://portal/server/load.php?type=itv&action=create_link", uri);
        Assert.Contains("cmd=ffmpeg%20http%3A%2F%2Flocalhost%2Fch%2F1_", uri);
        Assert.Equal(
            "http://portal/c/index.html",
            StalkerUris.BuildReferer("http://portal/c/"));
    }

    [Fact]
    public async Task ListChannelsAsync_MapsEpgKeysAndSendsMacAndToken()
    {
        var handler = new RecordingHandler(_ =>
            """
            {"js":{"data":[{"id":"chan1","name":"Notícias","cmd":"ffmpeg http://localhost/ch/chan1_"}]}}
            """);
        using var http = new HttpClient(handler);
        var options = new StalkerEpgOptions(
            "http://portal/c", "token", "news=chan1", "", "00:1A:2B:3C:4D:5E");
        using var source = new StalkerPortalSource(options, http);

        var channels = await source.ListChannelsAsync(CancellationToken.None);

        var channel = Assert.Single(channels);
        Assert.Equal("news", channel.EpgKey);
        Assert.Equal("chan1", channel.Id);
        Assert.Equal("http://portal/c", source.PortalUrl);
        Assert.Equal(2, handler.Requests.Count);
        var request = handler.Requests.Single(r => r.RequestUri!.Query.Contains("action=get_all_channels"));
        Assert.Contains("action=get_all_channels", request.RequestUri!.ToString());
        Assert.Contains("mac=00:1A:2B:3C:4D:5E", Cookie(request));
        Assert.Contains("token=token", Cookie(request));
    }

    [Fact]
    public async Task ResolveStreamUrlAsync_UsesCreateLinkAndStripsFfmpeg()
    {
        var handler = new RecordingHandler(_ =>
            """{"js":{"cmd":"ffmpeg http://cdn/live.m3u8","error":""}}""");
        using var http = new HttpClient(handler);
        using var source = new StalkerPortalSource(
            new StalkerEpgOptions("http://portal", "token"), http);

        var url = await source.ResolveStreamUrlAsync(
            "chan1", "ffmpeg http://localhost/ch/chan1_", CancellationToken.None);

        Assert.Equal("http://cdn/live.m3u8", url);
        Assert.Contains("action=create_link", Assert.Single(handler.Requests).RequestUri!.ToString());
    }

    [Fact]
    public async Task Requests_PerformHandshakeWhenTokenIsMissing()
    {
        var handler = new RecordingHandler(request =>
            request.RequestUri!.Query.Contains("action=handshake")
                ? """{"js":{"token":"fresh"}}"""
                : """{"js":{"data":[]}}""");
        using var http = new HttpClient(handler);
        var options = new StalkerEpgOptions(
            "http://portal/c", null, "", "", "00:1A:2B:3C:4D:5E");
        using var source = new StalkerPortalSource(options, http);

        await source.ListChannelsAsync(CancellationToken.None);

        Assert.Equal(4, handler.Requests.Count);
        Assert.Contains("action=handshake", handler.Requests[0].RequestUri!.ToString());
        Assert.Contains("action=get_profile", handler.Requests[1].RequestUri!.ToString());
        Assert.Contains("token=fresh", Cookie(handler.Requests[1]));
        Assert.Contains("mac=00:1A:2B:3C:4D:5E", Cookie(handler.Requests[1]));
    }

    private static string Cookie(HttpRequestMessage request) =>
        request.Headers.TryGetValues("Cookie", out var values)
            ? values.FirstOrDefault() ?? string.Empty
            : string.Empty;

    private sealed class RecordingHandler(Func<HttpRequestMessage, string> responder) : HttpMessageHandler
    {
        internal List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responder(request)),
                RequestMessage = request
            });
        }
    }
}
