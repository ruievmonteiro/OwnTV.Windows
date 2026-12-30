using System.Net;
using System.Net.Http;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Stalker;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// A direct-play Stalker VOD cmd is returned as-is (no create_link), with the playback
/// User-Agent and portal Referer still attached by the resolver. Synthetic handler only.
/// </summary>
public sealed class StalkerVodDirectPlayHeadersTests
{
    [Fact]
    public async Task DirectPlayVod_PreservesUserAgentAndReferer()
    {
        var handler = new ThrowingHandler();
        using var stalker = new StalkerVodSource(
            new StalkerEpgOptions("http://portal", "token"), new HttpClient(handler));
        var resolver = new VodPlaybackUrlResolver(stalker, "http://portal/c");

        var playback = await resolver.ResolveAsync(
            "stalkervod:http://cdn.example.com/movie.mp4?token=x", TestContext.Current.CancellationToken);

        Assert.Equal("http://cdn.example.com/movie.mp4?token=x", playback.Url);
        Assert.Equal("OwnTV/1.0", playback.UserAgent);
        Assert.Equal("http://portal/c/index.html", playback.Referer);
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task EpisodeResolution_PreservesHeadersAndSendsSeriesParam()
    {
        var handler = new MintingHandler();
        using var stalker = new StalkerVodSource(
            new StalkerEpgOptions("http://portal", "token"), new HttpClient(handler));
        var resolver = new VodPlaybackUrlResolver(stalker, "http://portal/c");

        var playback = await resolver.ResolveAsync(
            "stalkervod:series 55 ep3", TestContext.Current.CancellationToken,
            isEpisode: true, episodeNumber: 3);

        Assert.Equal("http://cdn/minted.m3u8", playback.Url);
        Assert.Equal("OwnTV/1.0", playback.UserAgent);
        Assert.Equal("http://portal/c/index.html", playback.Referer);
        Assert.Contains("&series=3", Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task FilmLookup_PreservesHeadersAndLinksThePortalFile()
    {
        var handler = new QueueHandler(
            """{"js":{"data":[{"id":"501","video_id":"99","cmd":"http://storage.example/x"}]}}""",
            """{"js":{"cmd":"ffmpeg http://cdn/minted.m3u8","error":""}}""");
        using var stalker = new StalkerVodSource(
            new StalkerEpgOptions("http://portal", "token"), new HttpClient(handler));
        var resolver = new VodPlaybackUrlResolver(stalker, "http://portal/c");

        var playback = await resolver.ResolveAsync(
            "stalkervod:vod_id 99 filename:film.mp4", TestContext.Current.CancellationToken, movieId: "m:99");

        Assert.Equal("http://cdn/minted.m3u8", playback.Url);
        Assert.Equal("OwnTV/1.0", playback.UserAgent);
        Assert.Equal("http://portal/c/index.html", playback.Referer);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("file_501", handler.Requests[1]);
    }

    [Fact]
    public async Task ResolveAsync_ForwardsMovieIdToStalkerVodSource()
    {
        var source = new CapturingVodSource();
        var resolver = new VodPlaybackUrlResolver(source, "http://portal/c");

        var moviePlayback = await resolver.ResolveAsync(
            "stalkervod:vod_id 99 filename:film.mp4", TestContext.Current.CancellationToken, movieId: "m:99");

        Assert.Equal("http://cdn/minted.m3u8", moviePlayback.Url);
        Assert.Equal("vod_id 99 filename:film.mp4", source.LastCmd);
        Assert.Equal("m:99", source.LastMovieId);
        Assert.False(source.LastIsEpisode);

        var seriesPlayback = await resolver.ResolveAsync(
            "stalkervod:series 55", TestContext.Current.CancellationToken);

        Assert.Equal("http://cdn/minted.m3u8", seriesPlayback.Url);
        Assert.Equal("series 55", source.LastCmd);
        Assert.Null(source.LastMovieId);
        Assert.False(source.LastIsEpisode);
    }

    private sealed class CapturingVodSource : IStalkerVodSource
    {
        public string PortalUrl => "http://portal";

        public string? LastCmd { get; private set; }

        public string? LastMovieId { get; private set; }

        public bool LastIsEpisode { get; private set; }

        public Task<VodCatalogBatch> ListAsync(VodKind kind, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<VodCatalogBatch> ListAllAsync(
            CancellationToken ct = default,
            IProgress<PlaylistImportProgress>? progress = null) => throw new NotSupportedException();

        public Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(string nativeId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<string> ResolveStreamUrlAsync(
            string cmd, CancellationToken ct = default, bool isEpisode = false,
            int? episodeNumber = null, string? movieId = null)
        {
            LastCmd = cmd;
            LastMovieId = movieId;
            LastIsEpisode = isEpisode;
            return Task.FromResult("http://cdn/minted.m3u8");
        }

        public void Dispose()
        {
        }
    }

    private sealed class QueueHandler(params string[] bodies) : HttpMessageHandler
    {
        private readonly Queue<string> _bodies = new(bodies);

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_bodies.Dequeue()),
                RequestMessage = request,
            });
        }
    }

    private sealed class MintingHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"js":{"cmd":"ffmpeg http://cdn/minted.m3u8","error":""}}"""),
                RequestMessage = request,
            });
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            throw new InvalidOperationException("No portal request expected for a direct-play cmd: " + request.RequestUri);
        }
    }
}
