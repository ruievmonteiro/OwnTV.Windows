using System.Net;
using System.Text;
using System.Text.Json;
using OwnTV.Application.Files;
using OwnTV.Application.Ports;
using OwnTV.Application.Vod;
using OwnTV.Core.Files;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Jellyfin slice over a synthetic HTTP handler with representative Jellyfin API responses:
/// discovery/version gate, password + Quick Connect sign-in, libraries/children pagination,
/// playback resolution with host-pinned direct targets, remote reporting, and per-profile
/// local progress. No real server or credentials.
/// </summary>
public sealed class JellyfinLibraryServiceTests
{
    private const string Token = "token-secret-xyz";

    private sealed record RecordedRequest(string Method, string Url, string? Authorization, string? Body);

    private sealed class FakeJellyfinHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];
        public string Version { get; set; } = "10.10.3";
        public bool QuickConnectEnabled { get; set; } = true;
        public bool CrossHostRedirect { get; set; }
        public bool EmptyShowEndpoints { get; set; }
        public bool Delay { get; set; }
        private int _quickConnectPolls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            Requests.Add(new RecordedRequest(
                request.Method.Method,
                request.RequestUri!.AbsoluteUri,
                request.Headers.Authorization?.ToString(),
                body));
            if (Delay)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }

            var path = request.RequestUri!.AbsolutePath;
            var query = ParseQuery(request.RequestUri.Query);
            return (request.Method.Method, path) switch
            {
                ("GET", "/System/Info/Public") => Json(new { ServerName = "TestFlix", Version }),
                ("POST", "/Users/AuthenticateByName") => body is not null && body.Contains("\"Pw\":\"correct\"")
                    ? Json(AuthJson())
                    : Status(HttpStatusCode.Unauthorized),
                ("POST", "/QuickConnect/Initiate") => QuickConnectEnabled
                    ? Json(new { Code = "123456", Secret = "qc-secret" })
                    : Status(HttpStatusCode.Unauthorized),
                ("GET", "/QuickConnect/Connect") => Json(new { Authenticated = ++_quickConnectPolls > 1 }),
                ("POST", "/Users/AuthenticateWithQuickConnect") => Json(AuthJson()),
                ("POST", "/Sessions/Logout") => Status(HttpStatusCode.NoContent),
                ("GET", "/UserViews") => JsonPage(
                [
                    Item("lib-movies", "Movies", "CollectionFolder", collectionType: "movies", isFolder: true),
                    Item("lib-tv", "Shows", "CollectionFolder", collectionType: "tvshows", isFolder: true),
                ]),
                ("GET", "/Items") => Items(request.RequestUri, query),
                ("GET", "/Shows/show-1/Seasons") => EmptyShowEndpoints
                    ? JsonPage([])
                    : JsonPage([Item("season-1", "Season 1", "Season", index: 1)]),
                ("GET", "/Shows/show-1/Episodes") => EmptyShowEndpoints
                    ? JsonPage([])
                    : JsonPage([
                        Item("ep-1", "Pilot", "Episode", index: 1, parentIndex: 1, seriesId: "show-1", mediaType: "Video"),
                    ]),
                ("POST", "/Items/m1/PlaybackInfo") => Json(PlaybackJson(direct: true)),
                ("POST", "/Items/m2/PlaybackInfo") => Json(PlaybackJson(direct: false)),
                ("GET", "/Videos/m1/stream") => CrossHostRedirect
                    ? Redirect("http://cdn.other.example/m1.mp4")
                    : new HttpResponseMessage(HttpStatusCode.OK),
                ("POST", "/Sessions/Playing") => Status(HttpStatusCode.NoContent),
                ("POST", "/Sessions/Playing/Progress") => Status(HttpStatusCode.NoContent),
                ("POST", "/Sessions/Playing/Stopped") => Status(HttpStatusCode.NoContent),
                ("POST", "/UserPlayedItems/m1") => Status(HttpStatusCode.NoContent),
                ("GET", "/UserItems/m1/UserData") => Json(new
                {
                    PlaybackPositionTicks = 1_200_000_000,
                    Played = false,
                    LastPlayedDate = "2024-06-01T00:00:00Z",
                }),
                ("GET", "/MediaSegments/m1") => Json(new
                {
                    Items = new object[]
                    {
                        new { Type = "Intro", StartTicks = 100_000_000, EndTicks = 200_000_000 },
                        new { Type = "Outro", StartTicks = 500_000_000, EndTicks = 600_000_000 },
                        new { Type = "Unknown", StartTicks = 0, EndTicks = 10 },
                    },
                }),
                _ => Status(HttpStatusCode.NotFound),
            };
        }

        private HttpResponseMessage Items(Uri requestUri, Dictionary<string, string> query)
        {
            var parent = query.GetValueOrDefault("ParentId", string.Empty);
            var startIndex = int.TryParse(query.GetValueOrDefault("StartIndex"), out var start) ? start : 0;
            var limit = int.TryParse(query.GetValueOrDefault("Limit"), out var lim) ? lim : 200;
            return parent switch
            {
                "lib-movies" => JsonPage([
                    Item("m1", "Alpha Movie", "Movie", mediaType: "Video", userData: true),
                    Item("m2", "Beta Movie", "Movie", mediaType: "Video"),
                ]),
                "biglib" => PageOf(
                    Enumerable.Range(startIndex, Math.Min(limit, 250 - startIndex)).Select(i =>
                        Item($"item-{i:D3}", $"Item {i:D3}", "Movie", mediaType: "Video")), 250),
                "brokenlib" => startIndex == 0
                    ? PageOf([Item("x1", "X1", "Movie"), Item("x2", "X2", "Movie")], total: 5)
                    : PageOf([], total: 5),
                "duplib" => PageOf([Item("d1", "D1", "Movie"), Item("d2", "D2", "Movie")], total: 5),
                "show-1" => JsonPage([
                    Item("season-1", "Season 1", "Season", index: 1, seriesId: "show-1"),
                    Item("ep-1", "Pilot", "Episode", index: 1, parentIndex: 1, seriesId: "show-1", mediaType: "Video"),
                    Item("ep-2", "Second", "Episode", index: 2, parentIndex: 1, seriesId: "show-1", mediaType: "Video"),
                ]),
                _ => Status(HttpStatusCode.NotFound),
            };

            HttpResponseMessage PageOf(IEnumerable<object> items, int total) =>
                Json(new { Items = items.ToArray(), TotalRecordCount = total });
        }

        private static object AuthJson() => new { User = new { Id = "user-1" }, AccessToken = Token };

        private static object Item(
            string id, string name, string type,
            string? collectionType = null, bool isFolder = false, string? mediaType = null,
            int? index = null, int? parentIndex = null, string? seriesId = null, bool userData = false) =>
            new
            {
                Id = id,
                Name = name,
                Type = type,
                CollectionType = collectionType,
                IsFolder = isFolder,
                MediaType = mediaType,
                IndexNumber = index,
                ParentIndexNumber = parentIndex,
                SeriesId = seriesId,
                RunTimeTicks = 6_000_000_000,
                UserData = userData
                    ? new { PlaybackPositionTicks = 1_200_000_000, Played = false, LastPlayedDate = "2024-06-01T00:00:00Z" }
                    : null,
            };

        private static object PlaybackJson(bool direct) => new
        {
            PlaySessionId = "ps-1",
            MediaSources = new object[]
            {
                new
                {
                    Id = "ms1",
                    SupportsDirectPlay = direct,
                    SupportsDirectStream = true,
                    SupportsTranscoding = true,
                    TranscodingUrl = direct ? null : "/Videos/m2/transcode.m3u8?api_key=leaked",
                    MediaStreams = new object[]
                    {
                        new
                        {
                            Type = "Subtitle", IsExternal = true, IsTextSubtitleStream = true,
                            Index = 2, Language = "en", Codec = "subrip", DisplayTitle = "English",
                            DeliveryUrl = "/Videos/m1/Subtitles/2/0/Stream.srt?api_key=leaked",
                        },
                        new
                        {
                            Type = "Subtitle", IsExternal = false, IsTextSubtitleStream = true,
                            Index = 3, Language = "pt", Codec = "srt", DeliveryUrl = "/Videos/m1/Subtitles/3/0/Stream.srt",
                        },
                    },
                },
            },
        };

        private static Dictionary<string, string> ParseQuery(string query) =>
            query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(pair => pair.Split('=', 2))
                .ToDictionary(parts => Uri.UnescapeDataString(parts[0]),
                    parts => parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty);

        private static HttpResponseMessage Json(object payload) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };

        private static HttpResponseMessage JsonPage(IEnumerable<object> items)
        {
            var array = items.ToArray();
            return Json(new { Items = array, TotalRecordCount = array.Length });
        }

        private static HttpResponseMessage Status(HttpStatusCode code) => new(code);

        private static HttpResponseMessage Redirect(string location)
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(location);
            return response;
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public TempMobileDatabase Temp { get; }
        public FakeJellyfinHandler Handler { get; }
        public JellyfinClient Client { get; }
        public JellyfinLibraryService Service { get; }
        public long ProfileA { get; }
        public long ProfileB { get; }

        private Fixture(TempMobileDatabase temp, FakeJellyfinHandler handler, JellyfinClient client,
            JellyfinLibraryService service, long profileA, long profileB)
        {
            Temp = temp;
            Handler = handler;
            Client = client;
            Service = service;
            ProfileA = profileA;
            ProfileB = profileB;
        }

        public static async Task<Fixture> CreateAsync(TimeSpan? requestTimeout = null, TimeSpan? pollInterval = null)
        {
            var temp = await TempMobileDatabase.CreateAsync();
            var handler = new FakeJellyfinHandler();
            var http = new HttpClient(handler);
            var client = new JellyfinClient(
                http, http, deviceName: "Test PC", requestTimeout: requestTimeout,
                quickConnectPollInterval: pollInterval ?? TimeSpan.Zero);
            var service = new JellyfinLibraryService(client, new LocalFileProgressStore(temp.Database));
            var profileA = await SeedProfileAsync(temp.Database, "Profile A");
            var profileB = await SeedProfileAsync(temp.Database, "Profile B");
            return new Fixture(temp, handler, client, service, profileA, profileB);
        }

        public async ValueTask DisposeAsync() => Temp.Dispose();

        private static async Task<long> SeedProfileAsync(MobileDatabase database, string name)
        {
            await using var connection = await database.OpenAsync();
            await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES($name,0,0,0,1) RETURNING id")
                .Bind("$name", name);
            return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    [Fact]
    public async Task Connect_PasswordLogin_ReturnsSessionAndLibraries_TokenRedactedEverywhere()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;

        var (server, session, libraries) = await fixture.Service.ConnectAsync("dav.test", "alice", "correct", ct);

        Assert.Equal("TestFlix", server.Name);
        Assert.Equal("user-1", session.UserId);
        Assert.Equal(["Movies", "Shows"], libraries.Select(item => item.Name).ToArray());
        Assert.DoesNotContain(Token, session.ToString());

        var authRequest = fixture.Handler.Requests.Single(request => request.Url.Contains("AuthenticateByName"));
        Assert.Contains("Client=\"OwnTV\"", authRequest.Authorization);
        Assert.DoesNotContain($"Token=\"{Token}\"", authRequest.Authorization);
        var viewsRequest = fixture.Handler.Requests.Single(request => request.Url.Contains("/UserViews"));
        Assert.Contains($"Token=\"{Token}\"", viewsRequest.Authorization);
    }

    [Fact]
    public async Task Connect_WrongPassword_401WithoutThePassword()
    {
        await using var fixture = await Fixture.CreateAsync();

        var ex = await Assert.ThrowsAsync<JellyfinFailureException>(
            () => fixture.Service.ConnectAsync("dav.test", "alice", "wrong-password"));

        Assert.Equal(401, ex.Status);
        Assert.DoesNotContain("wrong-password", ex.Message);
    }

    [Fact]
    public async Task Discover_TooOldServer_IsUnsupported()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.Version = "10.9.4";

        await Assert.ThrowsAsync<JellyfinUnsupportedVersionException>(
            () => fixture.Service.ConnectAsync("dav.test", "alice", "correct"));
    }

    [Fact]
    public async Task QuickConnect_CodeFlowAndDisabledServer()
    {
        await using var fixture = await Fixture.CreateAsync();
        string? shownCode = null;

        var (server, session, _) = await fixture.Service.ConnectWithCodeAsync(
            "dav.test", code => shownCode = code);

        Assert.Equal("123456", shownCode);
        Assert.Equal("user-1", session.UserId);
        Assert.Equal("TestFlix", server.Name);

        var handler2Fixture = await Fixture.CreateAsync();
        await using var _ = handler2Fixture;
        handler2Fixture.Handler.QuickConnectEnabled = false;
        await Assert.ThrowsAsync<JellyfinQuickConnectDisabledException>(
            () => handler2Fixture.Service.ConnectWithCodeAsync("dav.test", _ => { }));
    }

    [Fact]
    public async Task Browsing_PaginationAcross250Items_AndBrokenCatalogsFail()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var (_, session, _) = await fixture.Service.ConnectAsync("dav.test", "alice", "correct", ct);
        var server = new JellyfinServerInfo("TestFlix", "http://dav.test");

        var all = await fixture.Service.GetChildrenAsync(server, session, "biglib", ct);
        Assert.Equal(250, all.Count);
        Assert.Equal("item-249", all[^1].Id);

        var incomplete = await Assert.ThrowsAsync<IOException>(
            () => fixture.Service.GetChildrenAsync(server, session, "brokenlib", ct));
        Assert.Contains("Incomplete", incomplete.Message);

        var repeated = await Assert.ThrowsAsync<IOException>(
            () => fixture.Service.GetChildrenAsync(server, session, "duplib", ct));
        Assert.Contains("Repeated", repeated.Message);
    }

    [Fact]
    public async Task Show_DeeperEndpointsAndChildrenFallback()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var (_, session, _) = await fixture.Service.ConnectAsync("dav.test", "alice", "correct", ct);
        var server = new JellyfinServerInfo("TestFlix", "http://dav.test");

        var (seasons, episodes) = await fixture.Service.GetShowAsync(server, session, "show-1", ct);
        Assert.Equal(["Season 1"], seasons.Select(item => item.Name).ToArray());
        Assert.Equal(["Pilot"], episodes.Select(item => item.Name).ToArray());

        fixture.Handler.EmptyShowEndpoints = true;
        var (fallbackSeasons, fallbackEpisodes) = await fixture.Service.GetShowAsync(server, session, "show-1", ct);
        Assert.Equal(["Season 1"], fallbackSeasons.Select(item => item.Name).ToArray());
        Assert.Equal(["Pilot", "Second"], fallbackEpisodes.Select(item => item.Name).ToArray());
    }

    [Fact]
    public async Task Open_DirectPlay_HostPinnedHeaderServerResumeAndSubtitle()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var (server, session, _) = await fixture.Service.ConnectAsync("dav.test", "alice", "correct", ct);
        var children = await fixture.Service.GetChildrenAsync(server, session, "lib-movies", ct);
        var movie = children.Single(item => item.Id == "m1");

        var opened = await fixture.Service.OpenAsync(server, session, movie, fixture.ProfileA, ct);

        Assert.StartsWith("http://dav.test/Videos/m1/stream?", opened.Playback.Url);
        Assert.Contains("MediaSourceId=ms1", opened.Playback.Url);
        Assert.Contains("Authorization: MediaBrowser ", opened.Playback.HttpHeaders);
        Assert.Contains($"Token=\"{Token}\"", opened.Playback.HttpHeaders);
        Assert.Equal(120, opened.StartSeconds); // server resume: 1_200_000_000 ticks
        Assert.False(opened.Transcode);
        var subtitle = Assert.Single(opened.Subtitles);
        Assert.DoesNotContain("api_key", subtitle.Url);
        Assert.Equal("English", subtitle.Title);
        Assert.DoesNotContain(Token, opened.ToString());
        Assert.Contains(fixture.Handler.Requests, request => request.Url.Contains("/Sessions/Playing")
            && request.Body is not null && request.Body.Contains("\"PlaySessionId\":\"ps-1\""));
    }

    [Fact]
    public async Task Open_CrossHostDirectTarget_PlaysTargetHeaderless()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.CrossHostRedirect = true;
        var ct = CancellationToken.None;
        var (server, session, _) = await fixture.Service.ConnectAsync("dav.test", "alice", "correct", ct);
        var children = await fixture.Service.GetChildrenAsync(server, session, "lib-movies", ct);
        var movie = children.Single(item => item.Id == "m1");

        var opened = await fixture.Service.OpenAsync(server, session, movie, fixture.ProfileA, ct);

        Assert.Equal("http://cdn.other.example/m1.mp4", opened.Playback.Url);
        Assert.Null(opened.Playback.HttpHeaders);
    }

    [Fact]
    public async Task Open_TranscodeOnlySource_UsesServerTranscodeUrl()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var (server, session, _) = await fixture.Service.ConnectAsync("dav.test", "alice", "correct", ct);
        var children = await fixture.Service.GetChildrenAsync(server, session, "lib-movies", ct);
        var movie = children.Single(item => item.Id == "m2");

        var opened = await fixture.Service.OpenAsync(server, session, movie, fixture.ProfileA, ct);

        Assert.True(opened.Transcode);
        Assert.Equal("http://dav.test/Videos/m2/transcode.m3u8", opened.Playback.Url);
        Assert.DoesNotContain("api_key", opened.Playback.Url);
        Assert.Contains("Authorization: MediaBrowser ", opened.Playback.HttpHeaders);
    }

    [Fact]
    public async Task Progress_LocalPerProfileAndRemoteReporting()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var (server, session, _) = await fixture.Service.ConnectAsync("dav.test", "alice", "correct", ct);
        var children = await fixture.Service.GetChildrenAsync(server, session, "lib-movies", ct);
        var movie = children.Single(item => item.Id == "m1");

        var sessionA = await fixture.Service.OpenAsync(server, session, movie, fixture.ProfileA, ct);
        await fixture.Service.SaveProgressAsync(sessionA, new VodPlaybackSnapshot(300_000, 600_000, false), ct);

        // Remote PROGRESS report landed with ticks = ms * 10_000.
        var progressReport = fixture.Handler.Requests.FirstOrDefault(request => request.Url.Contains("/Sessions/Playing"));
        Assert.True(
            fixture.Handler.Requests.Any(request => request.Url.Contains("/Sessions/Playing/Progress")
                && request.Body is not null && request.Body.Contains("\"PositionTicks\":3000000000")),
            "Requests: " + string.Join(" | ", fixture.Handler.Requests.Select(request => $"{request.Method} {request.Url} body={request.Body}")));

        // Profile B still resumes from the server point; A resumes from its local save.
        var sessionB = await fixture.Service.OpenAsync(server, session, movie, fixture.ProfileB, ct);
        Assert.Equal(120, sessionB.StartSeconds);
        var sessionA2 = await fixture.Service.OpenAsync(server, session, movie, fixture.ProfileA, ct);
        Assert.Equal(300, sessionA2.StartSeconds);

        // Natural end: STOP + watched mark reported.
        await fixture.Service.SaveProgressAsync(sessionA2, new VodPlaybackSnapshot(600_000, 600_000, EndReached: true), ct);
        Assert.Contains(fixture.Handler.Requests, request => request.Url.Contains("/Sessions/Playing/Stopped"));
        Assert.Contains(fixture.Handler.Requests, request => request.Url.Contains("/UserPlayedItems/m1"));

        // The token appears in no locally stored progress representation.
        var stored = await fixture.Service.ObserveProgressAsync(fixture.ProfileA, ct);
        Assert.DoesNotContain(Token, string.Join(";", stored.Values.Select(value => value.ToString())));
    }

    [Fact]
    public async Task Segments_MapToPlayerSkipSegments()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var (server, session, _) = await fixture.Service.ConnectAsync("dav.test", "alice", "correct", ct);

        var segments = await fixture.Service.GetSkipSegmentsAsync(server, session, "m1", ct);

        Assert.Equal(2, segments.Count);
        Assert.Equal(SkipKind.Intro, segments[0].Kind);
        Assert.Equal((10_000L, 20_000L), (segments[0].StartMs, segments[0].EndMs));
        Assert.Equal(SkipKind.Credits, segments[1].Kind);
    }

    [Fact]
    public async Task CancellationAndTimeout_AreSurfacedDistinctly()
    {
        await using var fixture = await Fixture.CreateAsync(TimeSpan.FromMilliseconds(300));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Service.ConnectAsync("dav.test", "alice", "correct", cts.Token));

        fixture.Handler.Delay = true;
        await Assert.ThrowsAsync<TimeoutException>(
            () => fixture.Service.ConnectAsync("dav.test", "alice", "correct"));
    }
}
