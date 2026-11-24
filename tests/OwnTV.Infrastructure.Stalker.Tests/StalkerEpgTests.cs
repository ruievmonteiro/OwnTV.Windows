using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker.Tests;

public sealed class StalkerEpgTests
{
    [Fact]
    public void ParseStamp_ACceptsStalkerIsoAndDateOnlyOffsets()
    {
        Assert.Equal(
            new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero),
            StalkerEpgParser.ParseStamp("20260101120000 +0200"));

        Assert.Equal(
            new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero),
            StalkerEpgParser.ParseStamp("2026-01-01T12:00:00Z"));

        Assert.Equal(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            StalkerEpgParser.ParseStamp("20260101"));

        Assert.Null(StalkerEpgParser.ParseStamp("not a date"));
    }

    [Fact]
    public void Parser_ReadsProgrammesAndCatchupVariants()
    {
        const string xml = """
            <tv>
              <programme start="20260101120000 +0000" stop="20260101130000 +0000" channel="news">
                <title>Jornal</title>
                <desc>Notícias da tarde</desc>
                <catchup>http://portal/ts/news.ts</catchup>
              </programme>
              <programme start="20260101130000 +0000" stop="20260101140000 +0000" channel="sports">
                <title>Desporto</title>
                <properties><url>http://portal/ts/sports.ts</url></properties>
              </programme>
              <programme start="20260102120000 +0000" stop="20260101120000 +0000" channel="bad">
                <title>Intervalo inválido</title>
              </programme>
            </tv>
            """;

        var parsed = StalkerEpgParser.Parse(xml);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("news", parsed[0].ChannelKey);
        Assert.Equal("Jornal", parsed[0].Title);
        Assert.Equal("Notícias da tarde", parsed[0].Description);
        Assert.Equal("http://portal/ts/news.ts", parsed[0].CatchupUrl);
        Assert.Equal("sports", parsed[1].ChannelKey);
        Assert.Equal("http://portal/ts/sports.ts", parsed[1].CatchupUrl);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 13, 0, 0, TimeSpan.Zero), parsed[1].StartUtc);
    }

    [Fact]
    public void Parser_ReadsPortalJsonProgrammes()
    {
        const string json = """
            {"js":{"2710":[
              {"ch_id":"2710","name":"Jornal","descr":"Notícias",
               "start_timestamp":1767225600,"stop_timestamp":1767229200,
               "catchup":"http://portal/ts/news.ts"},
              {"ch_id":"2710","time":"2026-01-01 12:00:00","time_to":"2026-01-01 11:00:00",
               "name":"Intervalo inválido"}
            ]}}
            """;

        var parsed = StalkerEpgParser.Parse(json);
        var programme = Assert.Single(parsed);

        Assert.Equal("2710", programme.ChannelKey);
        Assert.Equal("Jornal", programme.Title);
        Assert.Equal("Notícias", programme.Description);
        Assert.Equal("http://portal/ts/news.ts", programme.CatchupUrl);
        Assert.Equal(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            programme.StartUtc);
    }

    [Fact]
    public void BuildUri_AppendsApiEscapesParametersAndToken()
    {
        var uri = StalkerEpgSource.BuildUri(
            "http://portal/stalker_portal/", "canal 1&2", "today", "tok&en");

        Assert.Equal("http://portal/server/load.php", uri[..uri.IndexOf('?')]);
        Assert.Contains("type=itv", uri);
        Assert.Contains("action=get_epg_info", uri);
        Assert.Contains("period=today", uri);
        Assert.Contains("channel_id=canal%201%262", uri);
        Assert.Contains("token=tok%26en", uri);
    }

    [Fact]
    public void PeriodsFor_IncludesOnlyAdjacentDays()
    {
        var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        var periods = StalkerEpgSource.PeriodsFor(today, today.AddDays(1));
        Assert.Equal(new[] { "today" }, periods);

        periods = StalkerEpgSource.PeriodsFor(today.AddDays(-1), today.AddDays(2));
        Assert.Equal(new[] { "yesterday", "today", "tomorrow" }, periods);
    }

    [Fact]
    public async Task FetchAsync_MapsFiltersAndDeduplicatesProgrammes()
    {
        var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        var from = today.AddDays(-1);
        var to = today.AddDays(2);

        var handler = new FakePortalHandler(today);
        using var http = new HttpClient(handler);
        var options = new StalkerEpgOptions(
            "http://portal", "token", "news=chan1", "", "00:1A:2B:3C:4D:5E");
        using var source = new StalkerEpgSource(options, http);

        var batch = await source.FetchAsync(
            new EpgRequest(["news", "sports"], from, to),
            CancellationToken.None);

        Assert.Equal(3, handler.Requests.Count); // 1 bulk probe + 2 channels x 1 numeric period
        Assert.Contains(handler.Requests, uri => uri.Query.Contains("period=72", StringComparison.Ordinal));
        Assert.All(handler.Cookies, value =>
            Assert.Contains("mac=00:1A:2B:3C:4D:5E", value));
        Assert.Equal(2, batch.Programmes.Count);

        var news = Assert.Single(batch.Programmes, p => p.ChannelKey == "news");
        Assert.Equal("Notícias mapeadas", news.Title);
        Assert.Equal("http://portal/ts/news.ts", news.CatchupUrl);

        var sports = Assert.Single(batch.Programmes, p => p.ChannelKey == "sports");
        Assert.Equal("Desporto", sports.Title);
        Assert.DoesNotContain(batch.Programmes, p => p.ChannelKey is "chan1" or "zzz" or "old");
    }

    [Fact]
    public async Task FetchAsync_ReportsProgressAndSkipsFailedChannels()
    {
        var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        var handler = new FakePortalHandler(today, "sports");
        using var http = new HttpClient(handler);
        var options = new StalkerEpgOptions(
            "http://portal", "token", "news=chan1", "", "00:1A:2B:3C:4D:5E");
        using var source = new StalkerEpgSource(options, http);
        var collector = new ProgressCollector();

        var batch = await source.FetchAsync(
            new EpgRequest(["news", "sports", "extra"], today, today.AddDays(1)),
            collector,
            CancellationToken.None);

        Assert.Equal(4, handler.Requests.Count); // 1 bulk probe + 3 channels
        var last = Assert.IsType<EpgFetchProgress>(collector.Values.Last());
        Assert.Equal(3, last.Total);
        Assert.Equal(3, last.Completed);
        Assert.Contains(batch.Programmes, p => p.ChannelKey == "news");
        Assert.DoesNotContain(batch.Programmes, p => p.ChannelKey == "sports");
    }

    [Fact]
    public async Task FetchAsync_ThrowsWhenEveryRequestFails()
    {
        var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        var handler = new FakePortalHandler(today, "chan1");
        using var http = new HttpClient(handler);
        var options = new StalkerEpgOptions(
            "http://portal", "token", "news=chan1", "", "00:1A:2B:3C:4D:5E");
        using var source = new StalkerEpgSource(options, http);

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.FetchAsync(
            new EpgRequest(["news"], today, today.AddDays(1)),
            CancellationToken.None));
    }

    [Fact]
    public async Task FetchAsync_UsesBulkEndpointWhenPortalSupportsIt()
    {
        var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        var from = today.AddHours(12);
        var to = from.AddHours(48);
        var start = from.AddHours(1).ToUnixTimeSeconds();
        var stop = start + 3600;
        var json = JsonSerializer.Serialize(new
        {
            js = new
            {
                data = new Dictionary<string, object>
                {
                    ["chan1"] = new[] { Program("Jornal", start, stop) },
                    ["sports"] = new[] { Program("Desporto", start, stop) }
                }
            }
        });

        var handler = new StubHandler(json);
        using var http = new HttpClient(handler);
        var options = new StalkerEpgOptions(
            "http://portal", "token", "news=chan1;sports=sports", "", "00:1A:2B:3C:4D:5E");
        using var source = new StalkerEpgSource(options, http);

        var batch = await source.FetchAsync(
            new EpgRequest(["news", "sports"], from, to), CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Contains("action=get_epg_info", request.Query);
        Assert.Contains("period=48", request.Query);
        Assert.DoesNotContain("channel_id", request.Query);
        Assert.Equal(2, batch.Programmes.Count);
        Assert.Contains(batch.Programmes, p => p.ChannelKey == "news" && p.Title == "Jornal");
        Assert.Contains(batch.Programmes, p => p.ChannelKey == "sports" && p.Title == "Desporto");
    }

    [Fact]
    public async Task FetchAsync_TranslatesBulkPortalIdsUsingCatalogMap()
    {
        var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        var from = today.AddHours(12);
        var to = from.AddHours(2);
        var json = JsonSerializer.Serialize(new
        {
            js = new
            {
                data = new Dictionary<string, object>
                {
                    ["2710"] = new[] { Program("Joker", from.ToUnixTimeSeconds(), to.ToUnixTimeSeconds()) }
                }
            }
        });

        var handler = new StubHandler(json);
        using var http = new HttpClient(handler);
        using var source = new StalkerEpgSource(
            new StalkerEpgOptions("http://portal", "token", "", "", "00:1A:2B:3C:4D:5E"), http);

        var batch = await source.FetchAsync(
            new EpgRequest(
                ["13thstreet.de"],
                from,
                to,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["2710"] = "13thstreet.de" }),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Contains("action=get_epg_info", request.Query);
        Assert.DoesNotContain("channel_id", request.Query);
        var programme = Assert.Single(batch.Programmes);
        Assert.Equal("13thstreet.de", programme.ChannelKey);
        Assert.Equal("Joker", programme.Title);
    }

    [Fact]
    public async Task FetchAsync_StopsWhenBulkHasDataButNoMatchingChannelIds()
    {
        var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        var from = today.AddHours(12);
        var to = from.AddHours(2);
        var json = JsonSerializer.Serialize(new
        {
            js = new
            {
                data = new Dictionary<string, object>
                {
                    ["9999"] = new[] { Program("Desconhecido", from.ToUnixTimeSeconds(), to.ToUnixTimeSeconds()) }
                }
            }
        });

        var handler = new StubHandler(json);
        using var http = new HttpClient(handler);
        using var source = new StalkerEpgSource(
            new StalkerEpgOptions("http://portal", "token", "", "", "00:1A:2B:3C:4D:5E"), http);

        await Assert.ThrowsAsync<StalkerEpgMappingException>(() => source.FetchAsync(
            new EpgRequest(["news"], from, to), CancellationToken.None));

        Assert.Single(handler.Requests);
    }

    private static object Program(string name, long start, long stop) => new
    {
        name,
        start_timestamp = start.ToString(System.Globalization.CultureInfo.InvariantCulture),
        stop_timestamp = stop.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        internal ConcurrentQueue<Uri> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            });
        }
    }

    private sealed class ProgressCollector : IProgress<EpgFetchProgress>
    {
        internal List<EpgFetchProgress> Values { get; } = [];

        public void Report(EpgFetchProgress value)
        {
            lock (Values)
            {
                Values.Add(value);
            }
        }
    }

    private sealed class FakePortalHandler(DateTimeOffset today, string? failingChannel = null) : HttpMessageHandler
    {
        internal ConcurrentQueue<Uri> Requests { get; } = new();
        internal ConcurrentQueue<string?> Cookies { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.RequestUri!);
            Cookies.Enqueue(request.Headers.TryGetValues("Cookie", out var values)
                ? values.FirstOrDefault()
                : null);
            var channel = QueryValue(request.RequestUri!, "channel_id");
            if (string.Equals(channel, failingChannel, StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }
            var xml = channel switch
            {
                "chan1" => Xml(
                    ("news", today.AddHours(12), today.AddHours(13), "Notícias mapeadas", "http://portal/ts/news.ts"),
                    ("old", today.AddDays(-10), today.AddDays(-9), "Antigo", null),
                    ("zzz", today.AddHours(15), today.AddHours(16), "Desconhecido", null)),
                "sports" => Xml(
                    ("sports", today.AddHours(18), today.AddHours(19), "Desporto", "http://portal/ts/sports.ts")),
                _ => "<tv />"
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml)
            });
        }

        private static string Xml(params (string Channel, DateTimeOffset Start, DateTimeOffset End, string Title, string? Catchup)[] rows)
        {
            var items = rows.Select(row =>
                $"""
                <programme start="{row.Start.UtcDateTime:yyyyMMddHHmmss} +0000" stop="{row.End.UtcDateTime:yyyyMMddHHmmss} +0000" channel="{row.Channel}">
                  <title>{row.Title}</title>
                  {(row.Catchup is null ? string.Empty : $"<catchup>{row.Catchup}</catchup>")}
                </programme>
                """);
            return "<tv>" + string.Concat(items) + "</tv>";
        }

        private static string? QueryValue(Uri uri, string name) =>
            uri.Query.TrimStart('?').Split('&')
                .Select(part => part.Split('=', 2))
                .Where(part => part.Length == 2 && part[0] == name)
                .Select(part => Uri.UnescapeDataString(part[1]))
                .FirstOrDefault();
    }
}
