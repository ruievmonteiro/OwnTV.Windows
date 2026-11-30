using System.Net;
using System.Net.Http;
using OwnTV.Application.Playback;
using OwnTV.Application.Ports;

namespace OwnTV.Player.Mpv.Tests;

public class TheIntroDbClientTests
{
    [Fact]
    public void ParseReadsV4ArraysAndIgnoresUnknownFields()
    {
        const string body = """
            {
              "intro": [{"start_ms": 1000, "end_ms": 11000}],
              "recap": [{"start_ms": 0, "end_ms": 0}],
              "credits": [],
              "preview": [{"start_ms": -5, "end_ms": 5000}],
              "tvdb_id": 81797
            }
            """;

        var parsed = TheIntroDbClient.Parse(body);
        Assert.Equal(3, parsed.Count);
        Assert.Equal(new SkipSegment(SkipKind.Intro, 1000, 11000), parsed[0]);
        Assert.Equal(new SkipSegment(SkipKind.Recap, 0, 0), parsed[1]);
        Assert.Equal(new SkipSegment(SkipKind.Preview, 0, 5000), parsed[2]);
    }

    [Fact]
    public void NormaliseMergesIntroCreditsIntoOneSkip()
    {
        var raw = new[]
        {
            new SkipSegment(SkipKind.Intro, 1_000, 6_000),
            new SkipSegment(SkipKind.Intro, 5_000, 9_000),
            new SkipSegment(SkipKind.Credits, 4_000, 9_500),
            new SkipSegment(SkipKind.Credits, 90_000, 95_000),
            new SkipSegment(SkipKind.Recap, 0, 1_000),
            new SkipSegment(SkipKind.Preview, 50_000, long.MaxValue),
        };

        var result = TheIntroDbClient.Normalise(raw, 100_000);
        Assert.Equal(3, result.Count);
        Assert.Equal(new SkipSegment(SkipKind.Intro, 1_000, 9_500), result[0]);
        Assert.Equal(new SkipSegment(SkipKind.Preview, 50_000, 100_000), result[1]);
        Assert.Equal(new SkipSegment(SkipKind.Credits, 90_000, 95_000), result[2]);
    }

    [Fact]
    public async Task LookupCachesTheAnswerAndSendsTheKeyOnlyAsBearer()
    {
        var handler = new StubHandler(_ => Response("""
            {"intro":[{"start_ms":0,"end_ms":5000}]}
            """));
        using var http = new HttpClient(handler);
        var client = new TheIntroDbClient(http);

        var first = await client.SegmentsAsync(42, null, null, 60_000, " secret ", CancellationToken.None);
        var second = await client.SegmentsAsync(42, null, null, 60_000, " secret ", CancellationToken.None);

        Assert.Equal(1, handler.Calls);
        Assert.Equal("Bearer secret", handler.Authorization);
        Assert.NotNull(handler.Url);
        Assert.False(handler.Url.Contains("secret", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(new SkipSegment(SkipKind.Intro, 0, 5_000), Assert.Single(first));
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task LookupFailuresAreSilent()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("offline"));
        using var http = new HttpClient(handler);
        var client = new TheIntroDbClient(http);

        var segments = await client.SegmentsAsync(42, null, null, 60_000, null, CancellationToken.None);
        Assert.Empty(segments);
    }

    [Fact]
    public async Task RateLimitBacksOffWithoutHammeringTheService()
    {
        var handler = new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("X-UsageLimit-Reset", "120");
            return response;
        });
        using var http = new HttpClient(handler);
        var client = new TheIntroDbClient(http);

        Assert.Empty(await client.SegmentsAsync(7, 1, 2, 60_000, null, CancellationToken.None));
        Assert.Empty(await client.SegmentsAsync(7, 1, 2, 60_000, null, CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    private static HttpResponseMessage Response(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body),
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Authorization { get; private set; }
        public string? Url { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            Authorization = request.Headers.Authorization?.ToString();
            Url = request.RequestUri?.ToString();
            return Task.FromResult(respond(request));
        }
    }
}
