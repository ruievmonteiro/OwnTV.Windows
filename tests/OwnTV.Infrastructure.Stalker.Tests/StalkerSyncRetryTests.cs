using System.Net;
using System.Net.Http.Headers;

namespace OwnTV.Infrastructure.Stalker.Tests;

/// <summary>
/// Sync page retry parity with Core 1.0.73 (D4): transient page failures (429/403/5xx, broken
/// connections) are retried up to 4 attempts with the Core backoff — own 3s/6s/12s spread ±20%,
/// Retry-After honoured only when longer, capped at 60s — then the existing skip-with-warning
/// applies. Deterministic: injected delay and jitter, fake handler, no real waits or portal.
/// </summary>
public sealed class StalkerSyncRetryTests
{
    private const string JsonContentType = "application/json";

    [Fact]
    public void PageBackoff_OwnWaitsGrowAndJitterSpreads()
    {
        Assert.Equal(TimeSpan.FromSeconds(3), StalkerVodSource.PageBackoff(1, null, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(6), StalkerVodSource.PageBackoff(2, null, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(12), StalkerVodSource.PageBackoff(3, null, 0.5));
        Assert.InRange(StalkerVodSource.PageBackoff(1, null, 0).TotalMilliseconds, 2399, 2401);
        Assert.InRange(StalkerVodSource.PageBackoff(1, null, 1).TotalMilliseconds, 3599, 3601);
    }

    [Fact]
    public void PageBackoff_RetryAfterNeverShortensAndIsCappedAt60s()
    {
        Assert.Equal(TimeSpan.FromSeconds(3), StalkerVodSource.PageBackoff(1, TimeSpan.Zero, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(3), StalkerVodSource.PageBackoff(1, TimeSpan.FromSeconds(1), 0.5));
        Assert.Equal(TimeSpan.FromSeconds(10), StalkerVodSource.PageBackoff(1, TimeSpan.FromSeconds(10), 0.5));
        Assert.Equal(TimeSpan.FromSeconds(60), StalkerVodSource.PageBackoff(1, TimeSpan.FromSeconds(120), 0.5));
        Assert.Equal(TimeSpan.FromSeconds(60), StalkerVodSource.PageBackoff(3, TimeSpan.FromSeconds(120), 0.5));
    }

    [Fact]
    public async Task ThrottledPage1_ThenSuccess_RecoversWithinTheSameSync()
    {
        var handler = new ScriptedHandler { VodPage1Failures = 1, Failure = () => Status(429) };
        var waits = new List<TimeSpan>();
        using var source = Source(handler, waits);

        var batch = await source.ListAllAsync(TestContext.Current.CancellationToken);

        Assert.Equal("m:5", Assert.Single(batch.Titles).Key.NativeId);
        Assert.Equal(2, handler.Count("type=vod", "&p=1"));
        Assert.Equal([TimeSpan.FromSeconds(3)], waits);
    }

    [Fact]
    public async Task RetryAfterZero_WaitsOwnBackoff()
    {
        var handler = new ScriptedHandler { VodPage1Failures = 1, Failure = () => Status(429, TimeSpan.Zero) };
        var waits = new List<TimeSpan>();
        using var source = Source(handler, waits);

        var batch = await source.ListAllAsync(TestContext.Current.CancellationToken);

        Assert.Single(batch.Titles);
        Assert.Equal([TimeSpan.FromSeconds(3)], waits);
    }

    [Fact]
    public async Task RetryAfterBelowOwnBackoff_IsNotTaken()
    {
        var handler = new ScriptedHandler { VodPage1Failures = 1, Failure = () => Status(429, TimeSpan.FromSeconds(1)) };
        var waits = new List<TimeSpan>();
        using var source = Source(handler, waits);

        var batch = await source.ListAllAsync(TestContext.Current.CancellationToken);

        Assert.Single(batch.Titles);
        Assert.Equal([TimeSpan.FromSeconds(3)], waits);
    }

    [Fact]
    public async Task RetryAfterAboveOwnBackoff_IsHonoured()
    {
        var handler = new ScriptedHandler { VodPage1Failures = 1, Failure = () => Status(429, TimeSpan.FromSeconds(10)) };
        var waits = new List<TimeSpan>();
        using var source = Source(handler, waits);

        var batch = await source.ListAllAsync(TestContext.Current.CancellationToken);

        Assert.Single(batch.Titles);
        Assert.Equal([TimeSpan.FromSeconds(10)], waits);
    }

    [Fact]
    public async Task RetryAfterAbove60Seconds_IsCapped()
    {
        var handler = new ScriptedHandler { VodPage1Failures = 1, Failure = () => Status(503, TimeSpan.FromSeconds(120)) };
        var waits = new List<TimeSpan>();
        using var source = Source(handler, waits);

        var batch = await source.ListAllAsync(TestContext.Current.CancellationToken);

        Assert.Single(batch.Titles);
        Assert.Equal([TimeSpan.FromSeconds(60)], waits);
    }

    [Fact]
    public async Task RepeatedTransientFailures_ExhaustAttempts_ThenSkipWithWarning()
    {
        var handler = new ScriptedHandler { VodPage1Failures = 99, Failure = () => Status(429) };
        var waits = new List<TimeSpan>();
        using var source = Source(handler, waits);

        var batch = await source.ListAllAsync(TestContext.Current.CancellationToken);

        Assert.Empty(batch.Titles);
        Assert.Equal(4, handler.Count("type=vod", "&p=1"));
        Assert.Equal(
            [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(12)],
            waits);
        Assert.Contains(batch.Warnings, warning => warning.Contains("Could not read Movie category 'Movies'"));
    }

    [Fact]
    public async Task NonTransient404_IsNotRetried()
    {
        var handler = new ScriptedHandler { VodPage1Failures = 99, Failure = () => Status(404) };
        var waits = new List<TimeSpan>();
        using var source = Source(handler, waits);

        var batch = await source.ListAllAsync(TestContext.Current.CancellationToken);

        Assert.Empty(batch.Titles);
        Assert.Equal(1, handler.Count("type=vod", "&p=1"));
        Assert.Empty(waits);
        Assert.Contains(batch.Warnings, warning => warning.Contains("Could not read Movie category 'Movies'"));
    }

    [Fact]
    public async Task Forbidden403_IsRetriedLikeCore()
    {
        var handler = new ScriptedHandler { VodPage1Failures = 1, Failure = () => Status(403) };
        var waits = new List<TimeSpan>();
        using var source = Source(handler, waits);

        var batch = await source.ListAllAsync(TestContext.Current.CancellationToken);

        Assert.Single(batch.Titles);
        Assert.Equal([TimeSpan.FromSeconds(3)], waits);
    }

    [Fact]
    public async Task CancellationDuringBackoffWait_AbortsSync()
    {
        var handler = new ScriptedHandler { VodPage1Failures = 1, Failure = () => Status(429) };
        var waits = new List<TimeSpan>();
        using var cts = new CancellationTokenSource();
        Func<TimeSpan, CancellationToken, Task> cancellingDelay = (wait, token) =>
        {
            waits.Add(wait);
            cts.Cancel();
            return Task.Delay(TimeSpan.FromSeconds(60), token);
        };
        using var source = new StalkerVodSource(
            new StalkerEpgOptions("http://portal", "token"), new HttpClient(handler),
            syncDelay: cancellingDelay, jitter: () => 0.5);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ListAllAsync(cts.Token));

        Assert.Equal([TimeSpan.FromSeconds(3)], waits);
        Assert.Equal(1, handler.Count("type=vod", "&p=1"));
    }

    [Fact]
    public async Task SubsequentPage503ThenSuccess_PreservesPagesAndIds()
    {
        var handler = new ScriptedHandler
        {
            Page1Body = """{"js":{"total_items":2,"max_page_items":1,"data":[{"id":"5","name":"Film"}]}}""",
            Page2Body = """{"js":{"total_items":2,"max_page_items":1,"data":[{"id":"6","name":"Film Two"}]}}""",
            VodPage2Failures = 1,
            Failure = () => Status(503),
        };
        var waits = new List<TimeSpan>();
        using var source = Source(handler, waits);

        var batch = await source.ListAllAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["m:5", "m:6"], batch.Titles.Select(title => title.Key.NativeId).OrderBy(id => id).ToArray());
        Assert.Equal(2, handler.Count("type=vod", "&p=2"));
        Assert.Equal([TimeSpan.FromSeconds(3)], waits);
    }

    private static StalkerVodSource Source(ScriptedHandler handler, List<TimeSpan> waits) =>
        new(
            new StalkerEpgOptions("http://portal", "token"),
            new HttpClient(handler),
            syncDelay: RecordingDelay(waits),
            jitter: () => 0.5);

    private static Func<TimeSpan, CancellationToken, Task> RecordingDelay(List<TimeSpan> waits) =>
        (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        };

    private static HttpResponseMessage Status(int code, TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)code);
        if (retryAfter is not null)
        {
            response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter.Value);
        }

        return response;
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public int VodPage1Failures { get; set; }
        public int VodPage2Failures { get; set; }
        public Func<HttpResponseMessage> Failure { get; init; } = () => new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        public string Page1Body { get; init; } =
            """{"js":{"total_items":1,"max_page_items":10,"data":[{"id":"5","name":"Film"}]}}""";
        public string Page2Body { get; init; } =
            """{"js":{"total_items":2,"max_page_items":1,"data":[{"id":"6","name":"Film Two"}]}}""";

        public int Count(params string[] fragments) =>
            Requests.Count(uri => fragments.All(uri.Contains));

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.ToString();
            Requests.Add(uri);

            HttpResponseMessage Response(string body) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, JsonContentType),
            };

            if (uri.Contains("action=get_categories"))
            {
                return Task.FromResult(uri.Contains("type=series")
                    ? Response("""{"js":{"data":[]}}""")
                    : Response("""{"js":{"data":[{"id":"12","title":"Movies"}]}}"""));
            }

            if (uri.Contains("get_ordered_list") && uri.Contains("type=vod") && uri.Contains("&p=1"))
            {
                if (VodPage1Failures > 0)
                {
                    VodPage1Failures--;
                    return Task.FromResult(Failure());
                }

                return Task.FromResult(Response(Page1Body));
            }

            if (uri.Contains("get_ordered_list") && uri.Contains("type=vod") && uri.Contains("&p=2"))
            {
                if (VodPage2Failures > 0)
                {
                    VodPage2Failures--;
                    return Task.FromResult(Failure());
                }

                return Task.FromResult(Response(Page2Body));
            }

            return Task.FromResult(Response("""{"js":{"total_items":0,"max_page_items":10,"data":[]}}"""));
        }
    }
}
