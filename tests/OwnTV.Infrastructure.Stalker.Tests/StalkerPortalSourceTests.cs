using System.Net;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker.Tests;

public sealed class StalkerPortalSourceTests
{
    [Fact]
    public void Parser_ReadsJsonAndXmlChannelLists()
    {
        const string json = """
            {
              "channels": [
                { "id": "1", "name": "Canal A", "category": "General", "logo": "http://logo/a.png" },
                { "id": 2, "title": "Rádio", "group": "Radio", "is_radio": 1 }
              ]
            }
            """;

        var fromJson = StalkerChannelParser.Parse(json);
        Assert.Equal(2, fromJson.Count);
        Assert.Equal("Canal A", fromJson[0].Name);
        Assert.Equal("General", fromJson[0].CategoryName);
        Assert.Equal("http://logo/a.png", fromJson[0].LogoUrl);
        Assert.True(fromJson[1].IsRadio);

        const string xml = """
            <tv>
              <channel id="news">
                <display-name>Notícias</display-name>
                <icon src="http://logo/news.png" />
                <category lang="en">News</category>
              </channel>
            </tv>
            """;

        var fromXml = StalkerChannelParser.Parse(xml);
        var channel = Assert.Single(fromXml);
        Assert.Equal("news", channel.Id);
        Assert.Equal("Notícias", channel.Name);
        Assert.Equal("News", channel.CategoryName);
    }

    [Fact]
    public void BuildStreamUri_UsesDefaultAndCustomTemplate()
    {
        var defaultUri = StalkerUris.BuildStreamUri("http://portal/", "chan 1", "tok", string.Empty);
        Assert.Equal(
            "http://portal/server/api/?action=get_stream&channel_id=chan%201&token=tok",
            defaultUri);

        var customUri = StalkerUris.BuildStreamUri(
            "http://portal", "chan 1", "tok&x", "{portal}/stream/{id}?t={token}");
        Assert.Equal(
            "http://portal/server/api/stream/chan%201?t=tok%26x",
            customUri);

        Assert.Throws<ArgumentException>(() => StalkerUris.BuildStreamUri(
            "http://portal", "1", null, "{portal}/stream"));
    }

    [Fact]
    public async Task ListChannelsAsync_MapsEpgKeysFromChannelMap()
    {
        using var http = new HttpClient(new PortalHandler(_ =>
            """
            [{"id":"chan1","name":"Notícias"},{"id":"sports","name":"Desporto"}]
            """));
        var options = new StalkerEpgOptions("http://portal", "token", "news=chan1");
        using var source = new StalkerPortalSource(options, http);

        var channels = await source.ListChannelsAsync(CancellationToken.None);

        Assert.Equal(2, channels.Count);
        Assert.Equal("news", channels[0].EpgKey);
        Assert.Equal("chan1", channels[0].Id);
        Assert.Equal("sports", channels[1].EpgKey);
        Assert.Equal("http://portal", source.PortalUrl);
    }

    [Fact]
    public async Task ResolveStreamUrlAsync_UsesFinalUriWhenBodyIsNotJson()
    {
        using var http = new HttpClient(new PortalHandler(_ => string.Empty));
        using var source = new StalkerPortalSource(
            new StalkerEpgOptions("http://portal", "token"), http);

        var url = await source.ResolveStreamUrlAsync("chan1", CancellationToken.None);

        Assert.Equal(
            "http://portal/server/api/?action=get_stream&channel_id=chan1&token=token",
            url);
    }

    [Fact]
    public async Task ResolveStreamUrlAsync_ReadsEmbeddedUrl()
    {
        using var http = new HttpClient(new PortalHandler(_ =>
            """{"url":"http://cdn/live.m3u8"}"""));
        using var source = new StalkerPortalSource(
            new StalkerEpgOptions("http://portal", "token"), http);

        var url = await source.ResolveStreamUrlAsync("chan1", CancellationToken.None);

        Assert.Equal("http://cdn/live.m3u8", url);
    }

    [Fact]
    public async Task Requests_IncludeMacCookie()
    {
        string? cookie = null;
        using var http = new HttpClient(new PortalHandler(request =>
        {
            cookie = request.Headers.TryGetValues("Cookie", out var values)
                ? values.FirstOrDefault()
                : null;
            return "[]";
        }));
        var options = new StalkerEpgOptions("http://portal", "token", "", "", "00:1A:2B:3C:4D:5E");
        using var source = new StalkerPortalSource(options, http);

        await source.ListChannelsAsync(CancellationToken.None);

        Assert.Equal("mac=00:1A:2B:3C:4D:5E; stb_lang=en;", cookie);
    }

    private sealed class PortalHandler(Func<HttpRequestMessage, string> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responder(request)),
                RequestMessage = request
            });
    }
}
