using System.Net;
using System.Text.Json;

namespace OwnTV.Infrastructure.Stalker.Tests;

/// <summary>
/// Film file lookup parity with Core 1.0.73 (D1): a film first links its portal file
/// (/media/file_&lt;id&gt;.mpg) through the ordered-list lookup — rows of other titles are never
/// linked, a portal listing other titles is not asked again for that portal, and any lookup
/// without a usable file falls back to the stored catalogue candidates. Synthetic handler only.
/// </summary>
public sealed class StalkerMovieFileLookupTests
{
    private const string MintedBody = """{"js":{"cmd":"ffmpeg http://cdn/minted.m3u8","error":""}}""";
    private const string CatalogueCmd = "vod_id 99 filename:film.mp4";

    [Fact]
    public async Task LookupWithOwnFile_ByVideoId_LinksMediaFilePath()
    {
        var handler = new QueueHandler(
            Ok("""{"js":{"data":[{"id":"501","video_id":"99","cmd":"http://storage.example/x"}]}}"""),
            Ok(MintedBody));
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            CatalogueCmd, TestContext.Current.CancellationToken, movieId: "m:99");

        Assert.Equal("http://cdn/minted.m3u8", url);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("movie_id=99", handler.Requests[0]);
        Assert.Contains("get_ordered_list", handler.Requests[0]);
        Assert.Contains("season_id=0", handler.Requests[0]);
        Assert.Contains("episode_id=0", handler.Requests[0]);
        Assert.Contains("create_link", handler.Requests[1]);
        Assert.Contains("file_501", handler.Requests[1]);
    }

    [Fact]
    public async Task LookupWithIsFileFlag_LinksMediaFilePath()
    {
        var handler = new QueueHandler(
            Ok("""{"js":{"data":[{"id":"502","is_file":1,"cmd":"http://storage.example/y"}]}}"""),
            Ok(MintedBody));
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            CatalogueCmd, TestContext.Current.CancellationToken, movieId: "99");

        Assert.Equal("http://cdn/minted.m3u8", url);
        Assert.Contains("file_502", handler.Requests[1]);
    }

    [Fact]
    public async Task LookupWithMediaCmd_KeepsTheMediaPath()
    {
        var handler = new QueueHandler(
            Ok("""{"js":{"data":[{"id":"503","video_id":"99","cmd":"ffmpeg /media/file_503.mp4"}]}}"""),
            Ok(MintedBody));
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            CatalogueCmd, TestContext.Current.CancellationToken, movieId: "99");

        Assert.Equal("http://cdn/minted.m3u8", url);
        Assert.Contains("file_503", handler.Requests[1]);
        Assert.DoesNotContain("file_503.mpg", handler.Requests[1]);
    }

    [Fact]
    public void VodFileCmd_RowOfAnotherTitle_IsNull()
    {
        using var doc = JsonDocument.Parse("""{"id":"501","video_id":"12345","cmd":"http://cdn/other.m3u8"}""");
        Assert.Null(StalkerVodParser.VodFileCmd(doc.RootElement, "99"));
    }

    [Fact]
    public void VodFileCmd_CatalogueTitleWithoutFileMarks_IsNull()
    {
        using var doc = JsonDocument.Parse("""{"id":"501","cmd":"http://cdn/other.m3u8"}""");
        Assert.Null(StalkerVodParser.VodFileCmd(doc.RootElement, "99"));
    }

    [Fact]
    public void VodFileCmd_MediaFileCmdWithoutId_IsKeptAsIs()
    {
        using var doc = JsonDocument.Parse("""{"video_id":"99","cmd":"repeat /media/file_77.mpg"}""");
        Assert.Equal("repeat /media/file_77.mpg", StalkerVodParser.VodFileCmd(doc.RootElement, "99"));
    }

    [Fact]
    public async Task LookupListingOtherTitles_UsesCatalogueCmd_AndIsMemoizedForThePortal()
    {
        var handler = new QueueHandler(
            Ok("""{"js":{"data":[{"id":"900","video_id":"12345","cmd":"http://cdn/other.m3u8"},{"id":"901","cmd":"http://cdn/other2.m3u8"}]}}"""),
            Ok(MintedBody),
            Ok("""{"js":{"cmd":"ffmpeg http://cdn/second.m3u8","error":""}}"""));
        using var source = VodSource(handler, RecordingDelay([]));

        var first = await source.ResolveStreamUrlAsync(
            CatalogueCmd, TestContext.Current.CancellationToken, movieId: "99");
        var second = await source.ResolveStreamUrlAsync(
            "vod_id 100 filename:second.mp4", TestContext.Current.CancellationToken, movieId: "100");

        Assert.Equal("http://cdn/minted.m3u8", first);
        Assert.Equal("http://cdn/second.m3u8", second);
        // Lookup + catalogue create_link, then create_link only (no second lookup).
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("get_ordered_list", handler.Requests[0]);
        Assert.DoesNotContain("get_ordered_list", handler.Requests[2]);
    }

    [Fact]
    public async Task OtherPortal_IsNotMemoizedByAnotherPortalsLookup()
    {
        var handler = new QueueHandler(
            Ok("""{"js":{"data":[{"id":"900","video_id":"12345","cmd":"http://cdn/other.m3u8"}]}}"""),
            Ok(MintedBody));
        using var source = VodSource(handler, RecordingDelay([]), portalUrl: "http://other-portal");

        var url = await source.ResolveStreamUrlAsync(
            CatalogueCmd, TestContext.Current.CancellationToken, movieId: "99");

        Assert.Equal("http://cdn/minted.m3u8", url);
        Assert.Contains("get_ordered_list", handler.Requests[0]);
        Assert.Contains("other-portal", handler.Requests[0]);
    }

    [Fact]
    public async Task LookupWithoutResults_FallsBackToCatalogueCmd()
    {
        var handler = new QueueHandler(Ok("""{"js":{"data":[]}}"""), Ok(MintedBody));
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            CatalogueCmd, TestContext.Current.CancellationToken, movieId: "99");

        Assert.Equal("http://cdn/minted.m3u8", url);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("create_link", handler.Requests[1]);
    }

    [Fact]
    public async Task LookupFailure_FallsBackToCatalogueCmd()
    {
        var handler = new QueueHandler(
            new HttpResponseMessage(HttpStatusCode.InternalServerError), Ok(MintedBody));
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            CatalogueCmd, TestContext.Current.CancellationToken, movieId: "99");

        Assert.Equal("http://cdn/minted.m3u8", url);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ThrottledLookup_RetriesThenLinksTheFile()
    {
        var handler = new QueueHandler(
            new HttpResponseMessage(HttpStatusCode.TooManyRequests),
            Ok("""{"js":{"data":[{"id":"501","video_id":"99","cmd":"http://storage.example/x"}]}}"""),
            Ok(MintedBody));
        var waits = new List<TimeSpan>();
        using var source = VodSource(handler, RecordingDelay(waits));

        var url = await source.ResolveStreamUrlAsync(
            CatalogueCmd, TestContext.Current.CancellationToken, movieId: "99");

        Assert.Equal("http://cdn/minted.m3u8", url);
        Assert.Equal([TimeSpan.FromSeconds(1)], waits);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("file_501", handler.Requests[2]);
    }

    [Fact]
    public async Task CancellationDuringLookupWait_AbortsWithoutFallbackStorm()
    {
        var handler = new QueueHandler(new HttpResponseMessage(HttpStatusCode.TooManyRequests), Ok(MintedBody));
        using var cts = new CancellationTokenSource();
        Func<TimeSpan, CancellationToken, Task> cancellingDelay = (_, token) =>
        {
            cts.Cancel();
            return Task.Delay(TimeSpan.FromSeconds(60), token);
        };
        using var source = VodSource(handler, cancellingDelay);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            source.ResolveStreamUrlAsync(CatalogueCmd, cts.Token, movieId: "99"));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Episode_NeverDoesTheFilmLookup()
    {
        var handler = new QueueHandler(Ok(MintedBody));
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "series 55 ep3", TestContext.Current.CancellationToken,
            isEpisode: true, episodeNumber: 3, movieId: "99");

        Assert.Equal("http://cdn/minted.m3u8", url);
        var request = Assert.Single(handler.Requests);
        Assert.DoesNotContain("get_ordered_list", request);
        Assert.Contains("&series=3", request);
    }

    [Fact]
    public async Task DirectPlayFilm_SkipsLookupEntirely()
    {
        var handler = new QueueHandler();
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "http://cdn.example.com/movie.mp4?token=x", TestContext.Current.CancellationToken, movieId: "99");

        Assert.Equal("http://cdn.example.com/movie.mp4?token=x", url);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task MovieIdRecoveredFromStoredFallbackCandidate()
    {
        var handler = new QueueHandler(
            Ok("""{"js":{"data":[{"id":"601","video_id":"77","cmd":"http://storage.example/z"}]}}"""),
            Ok(MintedBody));
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "vod_id 77 filename:film.mp4", TestContext.Current.CancellationToken);

        Assert.Equal("http://cdn/minted.m3u8", url);
        Assert.Contains("movie_id=77", handler.Requests[0]);
        Assert.Contains("file_601", handler.Requests[1]);
    }

    private static StalkerVodSource VodSource(
        QueueHandler handler,
        Func<TimeSpan, CancellationToken, Task> delay,
        string portalUrl = "http://portal") =>
        new(new StalkerEpgOptions(portalUrl, "token"), new HttpClient(handler), playbackDelay: delay);

    private static Func<TimeSpan, CancellationToken, Task> RecordingDelay(List<TimeSpan> waits) =>
        (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        };

    private static HttpResponseMessage Ok(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class QueueHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException("Unexpected portal request: " + request.RequestUri);
            }

            var response = _responses.Dequeue();
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
