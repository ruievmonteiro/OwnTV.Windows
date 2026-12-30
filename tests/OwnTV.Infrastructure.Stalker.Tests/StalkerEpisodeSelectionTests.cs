using System.Net;
using System.Net.Http.Headers;

namespace OwnTV.Infrastructure.Stalker.Tests;

/// <summary>
/// Episode selection parity with Core 1.0.73 (D2): an episode's catalog number is minted into
/// create_link as <c>series=&lt;ep&gt;</c>; films and Live never send it, and an episode without a
/// number sends none (but still resolves, with no direct-play bypass). Synthetic responses only.
/// </summary>
public sealed class StalkerEpisodeSelectionTests
{
    private const string MintedBody = """{"js":{"cmd":"ffmpeg http://cdn/minted.m3u8","error":""}}""";

    [Fact]
    public void BuildVodStreamUri_EpisodeNumber_AddsSeriesParam()
    {
        var uri = StalkerUris.BuildVodStreamUri("http://portal/c", false, "series 55 file", episode: 7);

        Assert.Contains("action=create_link", uri);
        Assert.Contains("&series=7", uri);
    }

    [Fact]
    public void BuildVodStreamUri_WithoutEpisode_HasNoSeriesParam()
    {
        var uri = StalkerUris.BuildVodStreamUri("http://portal/c", false, "vod_id 9 filename:film.mp4");

        Assert.DoesNotContain("series=", uri);
    }

    [Fact]
    public async Task EpisodeWithKnownNumber_SendsSeriesParam()
    {
        var handler = new QueueHandler(Ok(MintedBody));
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "series 55 ep7", TestContext.Current.CancellationToken, isEpisode: true, episodeNumber: 7);

        Assert.Equal("http://cdn/minted.m3u8", url);
        var request = Assert.Single(handler.Requests);
        Assert.Contains("action=create_link", request);
        Assert.Contains("&series=7", request);
    }

    [Fact]
    public async Task EpisodeNumber_IsTheCatalogNumber_NotTheListPosition()
    {
        // A single candidate whose catalog episode number is 42 (not position 1).
        var handler = new QueueHandler(Ok(MintedBody));
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "series 55 ep42", TestContext.Current.CancellationToken, isEpisode: true, episodeNumber: 42);

        Assert.Equal("http://cdn/minted.m3u8", url);
        Assert.Contains("&series=42", Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task EpisodeWithoutNumber_SendsNoSeriesParamButStillResolves()
    {
        var handler = new QueueHandler(Ok(MintedBody));
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "series 55 ep", TestContext.Current.CancellationToken, isEpisode: true, episodeNumber: null);

        Assert.Equal("http://cdn/minted.m3u8", url);
        Assert.DoesNotContain("series=", Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task EpisodeWithDirectCmd_WithoutNumber_IsNotBypassedAndSendsNoSeriesParam()
    {
        var handler = new QueueHandler(Ok(MintedBody));
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "http://cdn.example.com/episode.mp4?token=x",
            TestContext.Current.CancellationToken, isEpisode: true, episodeNumber: null);

        Assert.Equal("http://cdn/minted.m3u8", url);
        var request = Assert.Single(handler.Requests);
        Assert.Contains("action=create_link", request);
        Assert.DoesNotContain("series=", request);
    }

    [Fact]
    public async Task Film_SendsNoSeriesParam()
    {
        // The vod_id candidate also yields the native movie id, so the film lookup (empty here)
        // runs first; the create_link that follows must still carry no series=.
        var handler = new QueueHandler(Ok("""{"js":{"data":[]}}"""), Ok(MintedBody));
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "vod_id 9 filename:film.mp4", TestContext.Current.CancellationToken);

        Assert.Equal("http://cdn/minted.m3u8", url);
        Assert.Equal(2, handler.Requests.Count);
        Assert.DoesNotContain("series=", handler.Requests[1]);
    }

    [Fact]
    public async Task Live_SendsNoSeriesParam()
    {
        var handler = new QueueHandler(Ok("""{"js":{"cmd":"ffmpeg http://cdn/live.m3u8","error":""}}"""));
        using var source = new StalkerPortalSource(
            new StalkerEpgOptions("http://portal", "token"), new HttpClient(handler));

        var url = await source.ResolveStreamUrlAsync(
            "chan1", "ffmpeg http://localhost/ch/chan1_", TestContext.Current.CancellationToken);

        Assert.Equal("http://cdn/live.m3u8", url);
        Assert.DoesNotContain("series=", Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task ThrottledEpisodeRetry_PreservesSeriesParam()
    {
        var handler = new QueueHandler(TooManyRequests(), Ok(MintedBody));
        var waits = new List<TimeSpan>();
        using var source = VodSource(handler, RecordingDelay(waits));

        var url = await source.ResolveStreamUrlAsync(
            "series 55 ep7", TestContext.Current.CancellationToken, isEpisode: true, episodeNumber: 7);

        Assert.Equal("http://cdn/minted.m3u8", url);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Contains("&series=7", request));
        Assert.Equal([TimeSpan.FromSeconds(1)], waits);
    }

    private static StalkerVodSource VodSource(
        QueueHandler handler, Func<TimeSpan, CancellationToken, Task> delay) =>
        new(new StalkerEpgOptions("http://portal", "token"), new HttpClient(handler), playbackDelay: delay);

    private static Func<TimeSpan, CancellationToken, Task> RecordingDelay(List<TimeSpan> waits) =>
        (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        };

    private static HttpResponseMessage Ok(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static HttpResponseMessage TooManyRequests() =>
        new(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero) },
        };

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
