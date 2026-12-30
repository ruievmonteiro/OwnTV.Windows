using System.Net;
using System.Net.Http.Headers;

namespace OwnTV.Infrastructure.Stalker.Tests;

/// <summary>
/// Playback resilience parity with Core 1.0.73: throttled (429) play-time calls are retried
/// 1s/2s/3s (Retry-After honoured when longer, capped at 5s, 4 attempts in all), and direct-play
/// cmds are returned as-is without create_link — except series episodes, which always resolve.
/// Synthetic responses only, through a fake handler (no real portal, no credentials).
/// </summary>
public sealed class StalkerPlaybackResilienceTests
{
    private const string LiveOkBody = """{"js":{"cmd":"ffmpeg http://cdn/live.m3u8","error":""}}""";

    [Fact]
    public async Task Throttled429_ThenSuccess_RetriesAfterOneSecond()
    {
        var handler = new QueueHandler(TooManyRequests(), Ok(LiveOkBody));
        var waits = new List<TimeSpan>();
        using var source = PortalSource(handler, RecordingDelay(waits));

        var url = await source.ResolveStreamUrlAsync("chan1", "ffmpeg http://localhost/ch/chan1_", CancellationToken.None);

        Assert.Equal("http://cdn/live.m3u8", url);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal([TimeSpan.FromSeconds(1)], waits);
    }

    [Fact]
    public async Task RetryAfterZero_WaitsOwnBackoffInsteadOfAskingAtOnce()
    {
        var handler = new QueueHandler(TooManyRequests(TimeSpan.Zero), Ok(LiveOkBody));
        var waits = new List<TimeSpan>();
        using var source = PortalSource(handler, RecordingDelay(waits));

        var url = await source.ResolveStreamUrlAsync("chan1", "ffmpeg http://localhost/ch/chan1_", CancellationToken.None);

        Assert.Equal("http://cdn/live.m3u8", url);
        Assert.Equal([TimeSpan.FromSeconds(1)], waits);
    }

    [Fact]
    public async Task RetryAfterLongerThanBackoff_IsHonoured()
    {
        var handler = new QueueHandler(TooManyRequests(TimeSpan.FromSeconds(4)), Ok(LiveOkBody));
        var waits = new List<TimeSpan>();
        using var source = PortalSource(handler, RecordingDelay(waits));

        var url = await source.ResolveStreamUrlAsync("chan1", "ffmpeg http://localhost/ch/chan1_", CancellationToken.None);

        Assert.Equal("http://cdn/live.m3u8", url);
        Assert.Equal([TimeSpan.FromSeconds(4)], waits);
    }

    [Fact]
    public async Task RetryAfterAboveCap_IsLimitedToFiveSeconds()
    {
        var handler = new QueueHandler(TooManyRequests(TimeSpan.FromSeconds(30)), Ok(LiveOkBody));
        var waits = new List<TimeSpan>();
        using var source = PortalSource(handler, RecordingDelay(waits));

        var url = await source.ResolveStreamUrlAsync("chan1", "ffmpeg http://localhost/ch/chan1_", CancellationToken.None);

        Assert.Equal("http://cdn/live.m3u8", url);
        Assert.Equal([TimeSpan.FromSeconds(5)], waits);
    }

    [Fact]
    public async Task Throttled429_ExhaustsFourAttempts_AndPropagatesLast429()
    {
        var handler = new QueueHandler(TooManyRequests(), TooManyRequests(), TooManyRequests(), TooManyRequests());
        var waits = new List<TimeSpan>();
        using var source = PortalSource(handler, RecordingDelay(waits));

        var ex = await Assert.ThrowsAsync<StalkerHttpException>(() =>
            source.ResolveStreamUrlAsync("chan1", "ffmpeg http://localhost/ch/chan1_", CancellationToken.None));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(
            [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)],
            waits);
    }

    [Fact]
    public async Task Non429Error_IsNotRetried()
    {
        var handler = new QueueHandler(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var waits = new List<TimeSpan>();
        using var source = PortalSource(handler, RecordingDelay(waits));

        var ex = await Assert.ThrowsAsync<StalkerHttpException>(() =>
            source.ResolveStreamUrlAsync("chan1", "ffmpeg http://localhost/ch/chan1_", CancellationToken.None));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        Assert.Single(handler.Requests);
        Assert.Empty(waits);
    }

    [Fact]
    public async Task CancellationDuringWait_AbortsRetry()
    {
        var handler = new QueueHandler(TooManyRequests(), Ok(LiveOkBody));
        using var cts = new CancellationTokenSource();
        var waits = new List<TimeSpan>();
        Func<TimeSpan, CancellationToken, Task> cancellingDelay = (wait, token) =>
        {
            waits.Add(wait);
            cts.Cancel();
            return Task.Delay(TimeSpan.FromSeconds(60), token);
        };
        using var source = PortalSource(handler, cancellingDelay);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            source.ResolveStreamUrlAsync("chan1", "ffmpeg http://localhost/ch/chan1_", cts.Token));

        Assert.Single(handler.Requests);
        Assert.Equal([TimeSpan.FromSeconds(1)], waits);
    }

    [Fact]
    public async Task DirectPlay_FinalUrlWithQuery_ReturnedWithoutCreateLink()
    {
        var handler = new QueueHandler();
        using var source = PortalSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "chan1", "ffmpeg http://cdn.example.com/live/ch1.m3u8?token=abc", CancellationToken.None);

        Assert.Equal("http://cdn.example.com/live/ch1.m3u8?token=abc", url);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task DirectPlay_DottedPathWithoutQuery_ReturnedWithoutCreateLink()
    {
        var handler = new QueueHandler();
        using var source = PortalSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "chan1", "http://cdn.example.com/movie.mp4", CancellationToken.None);

        Assert.Equal("http://cdn.example.com/movie.mp4", url);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task PlaceholderLocalhost_GoesThroughCreateLink()
    {
        var handler = new QueueHandler(Ok(LiveOkBody));
        using var source = PortalSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "chan1", "ffmpeg http://localhost/ch/chan1_", CancellationToken.None);

        Assert.Equal("http://cdn/live.m3u8", url);
        Assert.Contains("action=create_link", Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task UrlWithoutDirectCriteria_GoesThroughCreateLink()
    {
        var handler = new QueueHandler(Ok(LiveOkBody));
        using var source = PortalSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "chan1", "http://cdn.example.com/ch/chan1_", CancellationToken.None);

        Assert.Equal("http://cdn/live.m3u8", url);
        Assert.Contains("action=create_link", Assert.Single(handler.Requests));
    }

    [Fact]
    public async Task FilmDirectPlay_ReturnedWithoutCreateLink()
    {
        var handler = new QueueHandler();
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "http://cdn.example.com/movie.mp4?token=x", TestContext.Current.CancellationToken);

        Assert.Equal("http://cdn.example.com/movie.mp4?token=x", url);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task EpisodeDirectPlay_IsNotBypassed_GoesThroughCreateLink()
    {
        var handler = new QueueHandler(Ok("""{"js":{"cmd":"ffmpeg http://cdn/minted.m3u8","error":""}}"""));
        using var source = VodSource(handler, RecordingDelay([]));

        var url = await source.ResolveStreamUrlAsync(
            "http://cdn.example.com/episode.mp4?token=x", TestContext.Current.CancellationToken, isEpisode: true);

        Assert.Equal("http://cdn/minted.m3u8", url);
        Assert.Contains("action=create_link", Assert.Single(handler.Requests));
    }

    private static StalkerPortalSource PortalSource(
        QueueHandler handler, Func<TimeSpan, CancellationToken, Task> delay) =>
        new(new StalkerEpgOptions("http://portal", "token"), new HttpClient(handler), delay);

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

    private static HttpResponseMessage TooManyRequests(TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        if (retryAfter is not null)
        {
            response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter.Value);
        }

        return response;
    }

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
