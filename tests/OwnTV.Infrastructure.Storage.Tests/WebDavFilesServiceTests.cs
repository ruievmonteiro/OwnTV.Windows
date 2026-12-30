using System.Net;
using System.Text;
using OwnTV.Application.Files;
using OwnTV.Application.Vod;
using OwnTV.Core.Files;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// WebDAV Files slice over a synthetic HTTP handler (no real server/network): 207 listings,
/// auth surface, error mapping, redirect refusal, timeout/cancellation, playback headers pinned
/// to the configured host, and per-profile progress through the real LocalFileProgressStore.
/// </summary>
public sealed class WebDavFilesServiceTests
{
    private const string Secret = "synthetic-distinctive-secret-7q2w";
    private static readonly WebDavCredentials Credentials = new("alice", Secret);
    private static readonly WebDavSource Source = WebDavSource.Parse("http://dav.test/media", "alice");

    private sealed record RecordedRequest(string Method, string Url, string? Depth, string? Authorization);

    private sealed class FakeWebDavHandler : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];
        public int? ForcedStatus { get; set; }
        public bool Delay { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(new RecordedRequest(
                request.Method.Method,
                request.RequestUri!.AbsoluteUri,
                request.Headers.TryGetValues("Depth", out var depths) ? string.Join(",", depths) : null,
                request.Headers.Authorization?.ToString()));

            if (Delay)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }

            if (ForcedStatus is { } status)
            {
                return new HttpResponseMessage((HttpStatusCode)status);
            }

            var path = request.RequestUri!.AbsolutePath;
            var depth = Requests[^1].Depth;
            var body = (path, depth) switch
            {
                ("/media/", "1") => RootListing,
                ("/media/Films/", "1") => FilmsListing,
                ("/media/Films/b.mkv", "0") => FileSize("b.mkv", 200),
                ("/media/Films/Filme%20Gr%C3%B6%C3%9Fe.mkv", "0") => FileSize("Filme%20Gr%C3%B6%C3%9Fe.mkv", 300),
                _ => null,
            };
            if (body is null)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.MultiStatus)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/xml"),
            };
        }

        private static string Response(string href, bool collection, long? size) =>
            $"""
            <D:response>
              <D:href>{href}</D:href>
              <D:propstat><D:prop>
                {(collection ? "<D:resourcetype><D:collection/></D:resourcetype>" : "")}
                {(size is { } value ? $"<D:getcontentlength>{value}</D:getcontentlength>" : "")}
                <D:getlastmodified>Mon, 01 Jan 2024 10:00:00 GMT</D:getlastmodified>
              </D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat>
            </D:response>
            """;

        private static string FileSize(string name, long size) =>
            $"""<?xml version="1.0"?><D:multistatus xmlns:D="DAV:">{Response("/media/Films/" + name, false, size)}</D:multistatus>""";

        private static string RootListing =>
            $"""
            <?xml version="1.0"?>
            <D:multistatus xmlns:D="DAV:">
              {Response("/media/", true, null)}
              {Response("/media/Films/", true, null)}
              {Response("/media/song.mp3", false, 50)}
            </D:multistatus>
            """;

        // Includes a deeper-than-one-level href, a cross-host href and a duplicate name:
        // Core's entries() filtering must drop all three.
        private static string FilmsListing =>
            $"""
            <?xml version="1.0"?>
            <multistatus xmlns="DAV:">
              {Response("/media/Films/", true, null).Replace("D:", "")}
              {Response("/media/Films/b.mkv", false, 200).Replace("D:", "")}
              {Response("/media/Films/Filme%20Gr%C3%B6%C3%9Fe.mkv", false, 300).Replace("D:", "")}
              {Response("/media/Films/Sub/", true, null).Replace("D:", "")}
              {Response("/media/Films/Sub/deep.mkv", false, 10).Replace("D:", "")}
              {Response("http://other.example/media/Films/evil.mkv", false, 10).Replace("D:", "")}
              {Response("/media/Films/b.mkv", false, 200).Replace("D:", "")}
            </multistatus>
            """;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public TempMobileDatabase Temp { get; }
        public FakeWebDavHandler Handler { get; }
        public WebDavFilesService Service { get; }
        public long ProfileA { get; }
        public long ProfileB { get; }

        private Fixture(TempMobileDatabase temp, FakeWebDavHandler handler, WebDavFilesService service, long profileA, long profileB)
        {
            Temp = temp;
            Handler = handler;
            Service = service;
            ProfileA = profileA;
            ProfileB = profileB;
        }

        public static async Task<Fixture> CreateAsync(TimeSpan? timeout = null)
        {
            var temp = await TempMobileDatabase.CreateAsync();
            var handler = new FakeWebDavHandler();
            var http = new HttpClient(handler);
            var service = new WebDavFilesService(
                new LocalFileProgressStore(temp.Database),
                new WebDavFileSystem(http, timeout));
            var profileA = await SeedProfileAsync(temp.Database, "Profile A");
            var profileB = await SeedProfileAsync(temp.Database, "Profile B");
            return new Fixture(temp, handler, service, profileA, profileB);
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
    public async Task List_Root207_DirectoriesAndFilesWithBasicAuth()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;

        var listing = await fixture.Service.ListAsync(Source, [], Credentials, ct);

        Assert.Equal(
            ["Films", "song.mp3"],
            listing.Visible(FileSort.Name, false).Select(file => file.Name).ToArray());
        var request = Assert.Single(fixture.Handler.Requests);
        Assert.Equal("PROPFIND", request.Method);
        Assert.Equal("1", request.Depth);
        Assert.Equal(WebDavAuth.HeaderValue(Credentials), request.Authorization);
    }

    [Fact]
    public async Task List_Films207_FiltersDeepCrossHostAndDuplicateHrefs_AndDecodesUnicode()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;

        var listing = await fixture.Service.ListAsync(Source, ["Films"], Credentials, ct);
        var visible = listing.Visible(FileSort.Name, false);

        Assert.Equal(
            ["Filme Größe.mkv", "Sub", "b.mkv"],
            visible.Select(file => file.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        var unicode = visible.Single(file => file.Name == "Filme Größe.mkv");
        Assert.Equal("http://dav.test/media/Films/Filme%20Gr%C3%B6%C3%9Fe.mkv", unicode.Location);
        Assert.DoesNotContain(visible, file => file.Name is "deep.mkv" or "evil.mkv");
    }

    [Fact]
    public async Task List_InvalidSegment_RejectedBeforeAnyRequest()
    {
        await using var fixture = await Fixture.CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(
            () => fixture.Service.ListAsync(Source, [".."], Credentials));

        Assert.Empty(fixture.Handler.Requests);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task List_ServerErrors_SurfaceStatusWithoutTheSecret(int status)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.ForcedStatus = status;

        var ex = await Assert.ThrowsAsync<WebDavException>(
            () => fixture.Service.ListAsync(Source, [], Credentials));
        Assert.Equal(status, ex.StatusCode);
        Assert.DoesNotContain(Secret, ex.Message);
    }

    [Fact]
    public async Task List_Redirect_IsRefusedAndNeverFollowedWithCredentials()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.ForcedStatus = 302;

        var ex = await Assert.ThrowsAsync<WebDavException>(
            () => fixture.Service.ListAsync(Source, [], Credentials));

        Assert.Equal(302, ex.StatusCode);
        // Exactly one request went out (to the configured host, with auth); nothing followed it anywhere.
        var request = Assert.Single(fixture.Handler.Requests);
        Assert.StartsWith("http://dav.test/", request.Url);
        Assert.Equal(WebDavAuth.HeaderValue(Credentials), request.Authorization);
    }

    [Fact]
    public async Task List_Timeout_SurfacesWithinTheConfiguredBudget()
    {
        await using var fixture = await Fixture.CreateAsync(TimeSpan.FromMilliseconds(300));
        fixture.Handler.Delay = true;

        await Assert.ThrowsAsync<TimeoutException>(
            () => fixture.Service.ListAsync(Source, [], Credentials, CancellationToken.None));
    }

    [Fact]
    public async Task List_Cancellation_PropagatesAsOperationCanceled()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Service.ListAsync(Source, [], Credentials, cts.Token));
    }

    [Fact]
    public async Task Open_PlaybackUrlCarriesBasicHeaderPinnedToConfiguredHost()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var listing = await fixture.Service.ListAsync(Source, ["Films"], Credentials, ct);
        var visible = listing.Visible(FileSort.Name, false);
        var selected = visible.Single(file => file.Name == "b.mkv");

        var session = await fixture.Service.OpenAsync(visible, selected, Source, fixture.ProfileA, Credentials, ct);

        Assert.Equal("http://dav.test/media/Films/b.mkv", session.Playback.Url);
        Assert.Equal(WebDavSource.Parse("http://dav.test").Host, new Uri(session.Playback.Url).Host);
        Assert.Equal("Authorization: " + WebDavAuth.HeaderValue(Credentials), session.Playback.HttpHeaders);
        Assert.DoesNotContain(Secret, session.Playback.HttpHeaders);
        Assert.DoesNotContain(Secret, session.Playback.Url);
        Assert.Equal(0, session.StartSeconds);
    }

    [Fact]
    public async Task Open_WithoutCredentials_SendsNoAuthHeader()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var listing = await fixture.Service.ListAsync(Source, ["Films"], null, ct);
        Assert.All(fixture.Handler.Requests, request => Assert.Null(request.Authorization));

        var visible = listing.Visible(FileSort.Name, false);
        var session = await fixture.Service.OpenAsync(
            visible, visible.Single(file => file.Name == "b.mkv"), Source, fixture.ProfileA, null, ct);
        Assert.Null(session.Playback.HttpHeaders);
    }

    [Fact]
    public async Task Open_CrossHostSelection_IsRefused()
    {
        await using var fixture = await Fixture.CreateAsync();
        var foreign = new LocalFile("http://other.example/media/Films/evil.mkv", "evil.mkv", LocalFileKind.Video, 10);
        var visible = new List<LocalFile> { foreign };

        await Assert.ThrowsAsync<ArgumentException>(
            () => fixture.Service.OpenAsync(visible, foreign, Source, fixture.ProfileA, Credentials));
    }

    [Fact]
    public async Task Progress_IsolatedPerProfile_AndSurvivesReopen()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var listing = await fixture.Service.ListAsync(Source, ["Films"], Credentials, ct);
        var visible = listing.Visible(FileSort.Name, false);
        var selected = visible.Single(file => file.Name == "b.mkv");

        var sessionA = await fixture.Service.OpenAsync(visible, selected, Source, fixture.ProfileA, Credentials, ct);
        await fixture.Service.SaveProgressAsync(sessionA, new VodPlaybackSnapshot(123_000, 600_000, false), ct);

        var sessionB = await fixture.Service.OpenAsync(visible, selected, Source, fixture.ProfileB, Credentials, ct);
        Assert.Equal(0, sessionB.StartSeconds);

        var reopened = new WebDavFilesService(
            new LocalFileProgressStore(fixture.Temp.Database),
            new WebDavFileSystem(new HttpClient(fixture.Handler)));
        var resumedA = await reopened.OpenAsync(visible, selected, Source, fixture.ProfileA, Credentials, ct);
        Assert.Equal(123, resumedA.StartSeconds);
    }

    [Fact]
    public async Task Open_MissingFile_Depth0NotFound_ThrowsFileNotFound()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = CancellationToken.None;
        var listing = await fixture.Service.ListAsync(Source, ["Films"], Credentials, ct);
        var visible = listing.Visible(FileSort.Name, false);
        var sub = visible.Single(file => file.Name == "Sub");

        // A folder is not playable, and a file the server 404s on Depth:0 is unavailable.
        await Assert.ThrowsAsync<ArgumentException>(
            () => fixture.Service.OpenAsync(visible, sub, Source, fixture.ProfileA, Credentials, ct));

        var ghost = new LocalFile("http://dav.test/media/Films/ghost.mkv", "ghost.mkv", LocalFileKind.Video, 10);
        await Assert.ThrowsAsync<FileNotFoundException>(
            () => fixture.Service.OpenAsync([ghost], ghost, Source, fixture.ProfileA, Credentials, ct));
    }
}
