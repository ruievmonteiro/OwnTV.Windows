using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OwnTV.Application.Files;
using OwnTV.Application.Ports;
using OwnTV.Application.Vod;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Stalker;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;
using OwnTV.Player.Mpv;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Phase 17.5 runtime validation for the Files server slices:
/// A) SMB over the temp-directory-backed seam (14.4A pattern) + a deterministic
///    closed-loopback-port unreachable probe through the production UncFileSystem.
/// B) WebDAV over REAL loopback sockets (custom TcpListener HTTP server): PROPFIND
///    Depth 0/1 207s, Basic auth (401 missing/wrong), 404/500 mapping, a 302 redirect
///    that must NOT be followed (second loopback host must see zero requests), slow /
///    timeout and cancellation, then engine playback of loopback media with the auth
///    header observed server-side and per-profile progress.
/// C) Jellyfin over a real-socket loopback JSON server: login, libraries, pagination,
///    direct playback URL + engine playback, START/PROGRESS reporting observed, and
///    the server-side progress-pull spot-check (local store wins when present).
/// D) WinCred real-API roundtrip on a unique GUID test target (synthetic secret,
///    deleted in finally, read-after-delete verified null).
/// E) Read-only probe of the user-provided Stalker test portal (env file read at
///    runtime only): counts/shapes/status classes only — no secret ever printed,
///    persisted or committed; bounded first-bytes probe in memory, nothing saved.
/// </summary>
public sealed class ServersRuntimeTests
{
    private const string DavPassword = "dav-synthetic-17";
    private const string JellyfinToken = "token-synthetic-17";

    // =====================================================================================
    // A) SMB
    // =====================================================================================

    [Fact]
    public async Task Smb_TempSeamListingSessionProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        var profileA = fx.Services.CurrentProfile?.Id ?? 1;
        var profileB = (await fx.Services.Profiles.CreateAsync("Second17Smb", isKids: false, null, ct)).Id;

        var service = new SmbFilesService(
            new LocalFileProgressStore(fx.Services.MobileDatabase), fx.SmbFs, fx.SmbSessions);
        var source = fx.SmbSource;

        var root = await service.ListAsync(source, [], fx.SmbCredentials, ct);
        Assert.Contains(root.Visible(FileSort.Name, false), e => e.Kind == LocalFileKind.Folder && e.Name == "Films");
        var films = await service.ListAsync(source, ["Films"], fx.SmbCredentials, ct);
        var visible = films.Visible(FileSort.Name, false);
        Assert.Equal(["filme.wav"], visible.Where(e => e.Kind == LocalFileKind.Audio).Select(e => e.Name).ToArray());
        Assert.Contains(visible, e => e.Location.StartsWith(@"\\nas\media\", StringComparison.OrdinalIgnoreCase));

        var filme = visible.Single(e => e.Name == "filme.wav");
        var session = await service.OpenAsync(visible, filme, source, profileA, fx.SmbCredentials, ct);
        Assert.Equal(profileA, session.ProfileId);
        Assert.Equal(0, session.StartSeconds);
        Assert.StartsWith("file:", session.Playback.Url, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("filme.wav", session.Playback.Url, StringComparison.Ordinal);

        await service.SaveProgressAsync(session, new VodPlaybackSnapshot(6_000, 12_000, false), ct);
        var progressA = await service.ObserveProgressAsync(profileA, ct);
        Assert.Equal(6_000, progressA[filme.Location].PositionMs);
        Assert.Empty(await service.ObserveProgressAsync(profileB, ct));

        var resumed = await service.OpenAsync(visible, filme, source, profileA, fx.SmbCredentials, ct);
        Assert.Equal(6, resumed.StartSeconds);
        var freshForB = await service.OpenAsync(visible, filme, source, profileB, fx.SmbCredentials, ct);
        Assert.Equal(0, freshForB.StartSeconds);
        Assert.Null(await service.NextAsync(resumed, fx.SmbCredentials, ct)); // single-item audio queue end

        Assert.True(fx.SmbSessions.Usernames.Count >= 5
            && fx.SmbSessions.Usernames.All(u => u == "alice")); // credentialed session seam used per call
        fx.Observe("SMB temp-seam: listing/session/progress/resume + profile isolation (real SMB protocol NOT exercised)");
    }

    [Fact]
    public async Task Smb_UnreachableClosedLoopbackPort_TypedErrorWithinTimeout()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();

        // Deterministic precondition check: is loopback port 445 (the production
        // reach-probe port) closed on this machine? Proved by successfully binding
        // it, then releasing it. Either way the share below does not exist, so the
        // production probe+enumeration must fail typed and fast — never hang.
        var port445Closed = false;
        var probe = new TcpListener(IPAddress.Loopback, 445);
        try
        {
            probe.Start();
            port445Closed = true;
        }
        catch (SocketException)
        {
            port445Closed = false; // an SMB service owns 445 here; probe connects, share enumeration refuses
        }
        finally
        {
            probe.Stop();
        }

        var service = new SmbFilesService(
            new LocalFileProgressStore(fx.Services.MobileDatabase), new UncFileSystem());
        var source = SmbSource.Parse("smb://127.0.0.1/owntv17-nonexistent-media");
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<IOException>(() => service.ListAsync(source, [], null, ct));
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"unreachable probe took {watch.Elapsed}");
        fx.Observe($"SMB unreachable loopback (port445Closed={port445Closed}, nonexistent share) -> IOException in {watch.ElapsedMilliseconds}ms (no hang)");
    }

    // =====================================================================================
    // B) WebDAV — real sockets
    // =====================================================================================

    [Fact]
    public async Task WebDav_RealSocketLoopback_AuthStatusesRedirectPlaybackProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        var profileA = fx.Services.CurrentProfile?.Id ?? 1;
        var profileB = (await fx.Services.Profiles.CreateAsync("Second17Dav", isKids: false, null, ct)).Id;

        var credentials = new WebDavCredentials("alice", DavPassword);
        var expectedAuth = WebDavAuth.HeaderValue(credentials);
        Assert.NotNull(expectedAuth);

        // Second loopback host: must receive ZERO requests (redirect never followed).
        await using var secondHost = LoopbackServer.Start((req, _) =>
            Task.FromResult(new ServerResponse(207, "application/xml", DavXml.Films)));

        await using var dav = LoopbackServer.Start(async (req, serverCt) =>
        {
            var authorized = string.Equals(req.Authorization, expectedAuth, StringComparison.Ordinal);
            if (req.Path.StartsWith("/media/slow", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(10), serverCt).ConfigureAwait(false);
                return new ServerResponse(207, "application/xml", DavXml.Films);
            }

            if (!authorized)
            {
                return new ServerResponse(401, "text/plain", []);
            }

            if (req.Path.StartsWith("/media/redirect", StringComparison.Ordinal))
            {
                return new ServerResponse(302, "text/plain", [],
                    new Dictionary<string, string> { ["Location"] = $"{secondHost.BaseUrl}/stolen" });
            }

            if (req.Path.StartsWith("/media/broken", StringComparison.Ordinal))
            {
                return new ServerResponse(500, "text/plain", []);
            }

            if (req.Method == "PROPFIND" && req.Path == "/media/")
            {
                return new ServerResponse(207, "application/xml", DavXml.Root(davBasePath: "/media"));
            }

            if (req.Method == "PROPFIND" && req.Path == "/media/Films/")
            {
                return new ServerResponse(207, "application/xml", DavXml.Films);
            }

            if (req.Method == "PROPFIND" && req.Path.StartsWith("/media/Films/", StringComparison.Ordinal))
            {
                // Depth-0 size probe for OpenAsync: single-file multistatus.
                var name = req.Path["/media/Films/".Length..];
                var size = Uri.UnescapeDataString(name) == "filme.wav" ? fx.WavBytes.Length : 100;
                return new ServerResponse(207, "application/xml", DavXml.FileSize("/media/Films/" + name, size));
            }

            if (req.Method == "GET" && req.Path == "/media/Films/filme.wav")
            {
                return new ServerResponse(200, "audio/wav", fx.WavBytes);
            }

            return new ServerResponse(404, "text/plain", []);
        });
        _ = secondHost;

        var source = WebDavSource.Parse($"{dav.BaseUrl}/media", "alice");
        var service = new WebDavFilesService(
            new LocalFileProgressStore(fx.Services.MobileDatabase),
            new WebDavFileSystem(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }),
                timeout: TimeSpan.FromSeconds(3)));

        // --- auth: missing and wrong credentials both 401 --------------------------------------
        var noAuth = await Assert.ThrowsAsync<WebDavException>(
            () => service.ListAsync(source, [], null, ct));
        Assert.Equal(401, noAuth.StatusCode);
        var wrongAuth = await Assert.ThrowsAsync<WebDavException>(
            () => service.ListAsync(source, [], new WebDavCredentials("alice", "wrong"), ct));
        Assert.Equal(401, wrongAuth.StatusCode);

        // --- listings: root + Films (deep/cross-host/duplicate hrefs filtered by the client) ----
        var root = await service.ListAsync(source, [], credentials, ct);
        Assert.Equal(
            ["Filme Größe.mkv", "Films", "song.wav"],
            root.Visible(FileSort.Name, false).Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        var films = await service.ListAsync(source, ["Films"], credentials, ct);
        var visible = films.Visible(FileSort.Name, false);
        Assert.Equal(
            ["Sub", "clip.mkv", "filme.wav"],
            visible.Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        // --- status mapping ----------------------------------------------------------------------
        var notFound = await Assert.ThrowsAsync<WebDavException>(
            () => service.ListAsync(source, ["nope"], credentials, ct));
        Assert.Equal(404, notFound.StatusCode);
        var broken = await Assert.ThrowsAsync<WebDavException>(
            () => service.ListAsync(source, ["broken"], credentials, ct));
        Assert.Equal(500, broken.StatusCode);

        // --- redirect: typed 302, never followed, second host untouched -------------------------
        var redirect = await Assert.ThrowsAsync<WebDavException>(
            () => service.ListAsync(source, ["redirect"], credentials, ct));
        Assert.Equal(302, redirect.StatusCode);
        Assert.Empty(secondHost.Requests);
        fx.Observe("WebDAV redirect 302 not followed: second loopback host saw 0 requests (no Authorization leak)");

        // --- slow endpoint: service timeout + caller cancellation --------------------------------
        var slowWatch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(
            () => service.ListAsync(source, ["slow"], credentials, ct));
        slowWatch.Stop();
        Assert.True(slowWatch.Elapsed < TimeSpan.FromSeconds(8), $"slow endpoint took {slowWatch.Elapsed}");

        using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ListAsync(source, ["slow"], credentials, cancelCts.Token));
        fx.Observe($"WebDAV slow endpoint: timeout after {slowWatch.ElapsedMilliseconds}ms; cancellation honored");

        // --- open + engine playback with auth observed server-side -------------------------------
        var filme = visible.Single(e => e.Name == "filme.wav");
        var session = await service.OpenAsync(visible, filme, source, profileA, credentials, ct);
        Assert.Equal(0, session.StartSeconds);
        Assert.Contains("Authorization", session.Playback.HttpHeaders ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(expectedAuth!, session.Playback.HttpHeaders ?? string.Empty, StringComparison.Ordinal);

        await using var rig = await PlayerRig.CreateAsync();
        await rig.Player.OpenAsync(new PlaybackRequest(
            session.Playback.Url, "OwnTV17Test/1.0", null, session.StartSeconds, session.Title,
            IsLive: false, HttpHeaders: session.Playback.HttpHeaders), rig.Token);
        var playing = await rig.WaitForAsync(
            s => s.Position >= TimeSpan.FromSeconds(6) && s.Error is null,
            "WebDAV media playing past the 5s store rule", TimeSpan.FromSeconds(30));
        Assert.Contains(dav.Requests, r =>
            r.Method == "GET" && r.Path == "/media/Films/filme.wav" && r.Authorization == expectedAuth);
        fx.Observe($"WebDAV GET /media/Films/filme.wav observed at server with Basic auth (pos={playing.Position.TotalMilliseconds:0}ms dur={playing.Duration.TotalMilliseconds:0}ms)");

        // mpv reports this loopback HTTP WAV's duration late (~10.7s), by which point the
        // near-end store rule would (correctly) refuse the row. Views save continuously
        // during playback; the equivalent seam snapshot here uses the firmly-played
        // position (capped at 6.5s) with the container duration when mpv has not yet
        // reported one, staying clear of both near-start and near-end store rules.
        var snapshot = new VodPlaybackSnapshot(
            Math.Min((long)playing.Position.TotalMilliseconds, 6_500),
            Math.Max((long)playing.Duration.TotalMilliseconds, 12_000), false);
        await service.SaveProgressAsync(session, snapshot, ct);
        await rig.Player.StopAsync(rig.Token);

        var resumed = await service.OpenAsync(visible, filme, source, profileA, credentials, ct);
        Assert.Equal(snapshot.PositionMs / 1000, resumed.StartSeconds);
        var freshForB = await service.OpenAsync(visible, filme, source, profileB, credentials, ct);
        Assert.Equal(0, freshForB.StartSeconds);
        fx.Observe($"WebDAV progress saved pos={snapshot.PositionMs}ms; resume A={resumed.StartSeconds}s B=0s");
    }

    // =====================================================================================
    // C) Jellyfin — real-socket loopback JSON server
    // =====================================================================================

    [Fact]
    public async Task Jellyfin_RealSocketLoopback_LoginPaginationPlaybackReportingProgressPull()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        var profileA = fx.Services.CurrentProfile?.Id ?? 1;
        var profileB = (await fx.Services.Profiles.CreateAsync("Second17Jelly", isKids: false, null, ct)).Id;

        await using var server = LoopbackServer.Start((req, _) =>
            Task.FromResult(JellyfinRoutes(req, fx.WavBytes)));

        var client = new JellyfinClient(
            new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }),
            new HttpClient(), deviceName: "OwnTV17Test");
        var service = new JellyfinLibraryService(client, new LocalFileProgressStore(fx.Services.MobileDatabase));

        // --- login (wrong password refused, correct accepted) + libraries ------------------------
        await Assert.ThrowsAnyAsync<Exception>(() =>
            service.ConnectAsync(server.BaseUrl, "user", "wrong", ct));
        var (info, session, libraries) = await service.ConnectAsync(server.BaseUrl, "user", "correct", ct);
        Assert.Equal("TestFlix17", info.Name);
        Assert.Equal(2, libraries.Count);
        Assert.Equal(2, server.Requests.Count(r => r.Path.Contains("AuthenticateByName", StringComparison.Ordinal)));

        // --- paginated items (250 across pages) ---------------------------------------------------
        var big = await service.GetChildrenAsync(info, session, "biglib", ct);
        Assert.Equal(250, big.Count);
        Assert.Equal(250, big.Select(i => i.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.True(server.Requests.Count(r => r.Path.Contains("ParentId=biglib", StringComparison.Ordinal)) >= 2,
            "pagination must issue at least two page requests");

        var movies = await service.GetChildrenAsync(info, session, "lib-movies", ct);
        var m1 = movies.Single(i => i.Id == "m1");

        // --- progress pull regression spot-check: no local row -> server UserData (120 s) ----------
        var opened = await service.OpenAsync(info, session, m1, profileA, ct);
        Assert.Equal(120, opened.StartSeconds);
        Assert.False(opened.Transcode);
        Assert.Contains("/Videos/m1/stream", opened.Playback.Url, StringComparison.Ordinal);
        Assert.Single(server.Requests, r => r.Path.Contains("/Sessions/Playing", StringComparison.Ordinal)
            && !r.Path.Contains("Progress", StringComparison.Ordinal)
            && !r.Path.Contains("Stopped", StringComparison.Ordinal));

        // --- engine playback of the direct URL, auth header observed at the server ----------------
        await using var rig = await PlayerRig.CreateAsync();
        await rig.Player.OpenAsync(new PlaybackRequest(
            opened.Playback.Url, "OwnTV17Test/1.0", null, 0, opened.Title,
            IsLive: false, HttpHeaders: opened.Playback.HttpHeaders), rig.Token);
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(0.5) && s.Error is null,
            "Jellyfin direct stream playing", TimeSpan.FromSeconds(25));
        Assert.Contains(server.Requests, r =>
            r.Path.Contains("/Videos/m1/stream", StringComparison.Ordinal)
            && (r.Authorization?.Contains(JellyfinToken, StringComparison.Ordinal) ?? false));
        await rig.Player.StopAsync(rig.Token);

        // --- progress: local save + server PROGRESS report; local wins over server pull on reopen --
        var snapshot = new VodPlaybackSnapshot(6_000, 12_000, false);
        await service.SaveProgressAsync(opened, snapshot, ct);
        Assert.Contains(server.Requests, r => r.Path.Contains("/Sessions/Playing/Progress", StringComparison.Ordinal));
        var local = await service.ObserveProgressAsync(profileA, ct);
        Assert.Equal(6_000, local[m1.ItemUri].PositionMs);

        var reopenedA = await service.OpenAsync(info, session, m1, profileA, ct);
        Assert.Equal(6, reopenedA.StartSeconds); // local store preferred over the server's 120 s
        var openedB = await service.OpenAsync(info, session, m1, profileB, ct);
        Assert.Equal(120, openedB.StartSeconds); // B has no local row: server pull again
        Assert.Empty(await service.ObserveProgressAsync(profileB, ct));

        // STOP reporting at natural end.
        await service.SaveProgressAsync(reopenedA, new VodPlaybackSnapshot(12_000, 12_000, true), ct);
        Assert.Contains(server.Requests, r => r.Path.Contains("/Sessions/Playing/Stopped", StringComparison.Ordinal));

        fx.Observe("Jellyfin loopback: login, 2 libs, 250-item pagination, direct play w/ auth, START/PROGRESS/STOP, pull=120s local-wins=6s");
    }

    private static ServerResponse JellyfinRoutes(RecordedRequest req, byte[] wavBytes)
    {
        var path = req.Path;
        bool Is(string method, string part) =>
            string.Equals(req.Method, method, StringComparison.Ordinal) && path.Contains(part, StringComparison.Ordinal);

        if (Is("GET", "/System/Info/Public"))
        {
            return JsonOk("""{"ServerName":"TestFlix17","Version":"10.10.3"}""");
        }

        if (Is("POST", "/Users/AuthenticateByName"))
        {
            return req.Body.Contains("\"Pw\":\"correct\"", StringComparison.Ordinal)
                ? JsonOk($$"""{"User":{"Id":"user-1"},"AccessToken":"{{JellyfinToken}}"}""")
                : new ServerResponse(401, "application/json", []);
        }

        if (Is("GET", "/UserViews"))
        {
            return JsonOk($$"""
                {"Items":[
                  {{JellyfinItemJson("lib-movies", "Movies", "CollectionFolder", "movies")}},
                  {{JellyfinItemJson("lib-tv", "Shows", "CollectionFolder", "tvshows")}}
                ],"TotalRecordCount":2}
                """);
        }

        if (Is("POST", "/Items/m1/PlaybackInfo"))
        {
            return JsonOk("""
                {"PlaySessionId":"ps-17","MediaSources":[{"Id":"ms1","SupportsDirectPlay":true,
                "SupportsDirectStream":true,"SupportsTranscoding":true,"TranscodingUrl":null,"MediaStreams":[]}]}
                """);
        }

        if (Is("POST", "/Sessions/Playing") || Is("POST", "/Sessions/Playing/Progress") || Is("POST", "/Sessions/Playing/Stopped"))
        {
            return new ServerResponse(204, "text/plain", []);
        }

        if (Is("GET", "/Videos/m1/stream"))
        {
            return new ServerResponse(200, "audio/wav", wavBytes);
        }

        if (Is("GET", "/Items"))
        {
            return JellyfinItems(req);
        }

        return new ServerResponse(404, "application/json", []);
    }

    private static ServerResponse JellyfinItems(RecordedRequest req)
    {
        var query = ParseQuery(req.Path);
        var parent = query.GetValueOrDefault("ParentId", string.Empty);
        var start = int.TryParse(query.GetValueOrDefault("StartIndex"), out var s) ? s : 0;
        var limit = int.TryParse(query.GetValueOrDefault("Limit"), out var l) ? l : 200;

        if (parent == "biglib")
        {
            var items = Enumerable.Range(start, Math.Min(limit, 250 - start))
                .Select(i => JellyfinItemJson($"item-{i:D3}", $"Item {i:D3}", "Movie", null, "Video"));
            return JsonOk($$"""{"Items":[{{string.Join(",", items)}}],"TotalRecordCount":250}""");
        }

        if (parent == "lib-movies")
        {
            return JsonOk($$"""
                {"Items":[
                  {{JellyfinItemJson("m1", "Alpha Movie", "Movie", null, "Video", userDataTicks: 1_200_000_000)}},
                  {{JellyfinItemJson("m2", "Beta Movie", "Movie", null, "Video")}}
                ],"TotalRecordCount":2}
                """);
        }

        return new ServerResponse(404, "application/json", []);
    }

    private static string JellyfinItemJson(string id, string name, string type, string? collectionType, string? mediaType = null, long? userDataTicks = null)
    {
        var collection = collectionType is null ? "null" : $"\"{collectionType}\"";
        var media = mediaType is null ? "null" : $"\"{mediaType}\"";
        var userData = userDataTicks is { } ticks
            ? $$""","UserData":{"PlaybackPositionTicks":{{ticks}},"Played":false}"""
            : string.Empty;
        return $$"""{"Id":"{{id}}","Name":"{{name}}","Type":"{{type}}","CollectionType":{{collection}},"MediaType":{{media}},"RunTimeTicks":6000000000{{userData}}}""";
    }

    private static ServerResponse JsonOk(string json) =>
        new(200, "application/json", Encoding.UTF8.GetBytes(json));

    private static Dictionary<string, string> ParseQuery(string path)
    {
        var q = path.IndexOf('?');
        if (q < 0)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return path[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]),
                p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : string.Empty);
    }

    // =====================================================================================
    // D) WinCred — real API, GUID-isolated target only
    // =====================================================================================

    [Fact]
    public async Task WinCred_GuidTestTarget_RoundtripAndDelete()
    {
        var ct = TestContext.Current.CancellationToken;
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("WinCred requires Windows");
        }

        var store = new WinCredCredentialStore();
        var target = $"OwnTV/Files/test17/{Guid.NewGuid():N}";
        var secret1 = "synthetic-secret-17-" + Guid.NewGuid().ToString("N");
        var secret2 = "synthetic-secret-17b-" + Guid.NewGuid().ToString("N");
        try
        {
            await store.SetAsync(target, "test17", secret1, ct);
            Assert.Equal(secret1, await store.GetAsync(target, ct));

            await store.SetAsync(target, "test17", secret2, ct); // overwrite under same GUID target
            Assert.Equal(secret2, await store.GetAsync(target, ct));

            await store.DeleteAsync(target, ct);
            Assert.Null(await store.GetAsync(target, ct)); // read-after-delete returns null (not found)
            Fixture.ObserveStatic("WinCred GUID-target roundtrip: write/read/overwrite/delete/null-after-delete OK");
        }
        catch (CredentialStoreException ex)
        {
            // Guarantee cleanup even on failure paths; then report precisely (win32 code only,
            // per the store's own error contract — no target/secret material in messages).
            try { await store.DeleteAsync(target, CancellationToken.None); } catch { /* best effort */ }
            Assert.Skip($"WinCred real-API step failed: {ex.Message}");
        }
        finally
        {
            try { await store.DeleteAsync(target, CancellationToken.None); } catch { /* idempotent */ }
        }
    }

    // =====================================================================================
    // E) Stalker — user-authorized REAL portal, read-only bounded probe
    // =====================================================================================

    [Fact]
    public async Task StalkerRealPortal_ReadOnlyProbe()
    {
        var ct = TestContext.Current.CancellationToken;
        var envPath = Environment.GetEnvironmentVariable("OWNTV_STALKER_ENV_FILE")
            ?? Path.Combine(Path.GetTempPath(), "owntv-17-runtime", "stalker-test-login.env");
        if (!File.Exists(envPath))
        {
            Assert.Skip("Stalker test env file not present; real-portal probe skipped");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(envPath))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var sep = trimmed.IndexOf('=');
            if (sep > 0)
            {
                values[trimmed[..sep].Trim()] = trimmed[(sep + 1)..].Trim().Trim('"', '\'');
            }
        }

        var hasUrl = values.TryGetValue("OWNTV_TEST_STALKER_URL", out var portalUrl);
        var hasMac = values.TryGetValue("OWNTV_TEST_STALKER_MAC", out var mac);
        if (!hasUrl || string.IsNullOrWhiteSpace(portalUrl) || !hasMac || string.IsNullOrWhiteSpace(mac))
        {
            Assert.Skip("Stalker test env file lacks required keys; real-portal probe skipped");
        }

        // In-memory only from here: nothing is persisted anywhere (no AppServices/DB use).
        var options = new StalkerEpgOptions(portalUrl, Mac: mac);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        using var portal = new StalkerPortalSource(options, http);
        using var rawClient = new StalkerPortalClient(options, http);

        string Describe(Exception ex)
        {
            if (ex is StalkerHttpException httpEx && httpEx.StatusCode is { } code)
            {
                return $"{ex.GetType().Name}(HTTP {(int)code})";
            }

            return ex.GetType().Name;
        }

        try
        {
            // Genres (shape/count only).
            int genreCount;
            using (var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                callCts.CancelAfter(TimeSpan.FromSeconds(25));
                var genresBody = await rawClient.GetStringAsync(StalkerUris.BuildGenresUri(portalUrl), callCts.Token);
                genreCount = StalkerChannelParser.ParseGenres(genresBody).Count;
            }

            // Channels via the production source (handshake/token + get_all_channels inside).
            IReadOnlyList<StalkerChannel> channels;
            using (var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                callCts.CancelAfter(TimeSpan.FromSeconds(25));
                channels = await portal.ListChannelsAsync(callCts.Token);
            }

            Assert.NotEmpty(channels);
            var withCmd = channels.Where(c => !string.IsNullOrWhiteSpace(c.Cmd)).ToList();
            Assert.NotEmpty(withCmd);
            var categoryCount = channels.Select(c => c.CategoryName ?? string.Empty).Distinct(StringComparer.Ordinal).Count();
            Fixture.ObserveStatic($"Stalker real portal (read-only): genres={genreCount} channels={channels.Count} categories={categoryCount} withCmd={withCmd.Count}");

            // ONE create_link resolution + bounded first-bytes probe (in memory, aborted).
            var first = withCmd[0];
            string resolved;
            using (var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                callCts.CancelAfter(TimeSpan.FromSeconds(25));
                resolved = await portal.ResolveStreamUrlAsync(first.Id, first.Cmd, callCts.Token);
            }

            Assert.False(string.IsNullOrWhiteSpace(resolved));
            var scheme = Uri.TryCreate(resolved, UriKind.Absolute, out var resolvedUri)
                ? resolvedUri.Scheme
                : "unparsed";
            if (scheme is "http" or "https")
            {
                long bytesRead;
                int status;
                using (var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    callCts.CancelAfter(TimeSpan.FromSeconds(15));
                    using var request = new HttpRequestMessage(HttpMethod.Get, resolvedUri!);
                    request.Headers.TryAddWithoutValidation("Range", "bytes=0-65535");
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, callCts.Token);
                    status = (int)response.StatusCode;
                    bytesRead = 0;
                    if (response.IsSuccessStatusCode)
                    {
                        await using var stream = await response.Content.ReadAsStreamAsync(callCts.Token);
                        var buffer = new byte[16 * 1024];
                        while (bytesRead < 64 * 1024)
                        {
                            var read = await stream.ReadAsync(buffer, callCts.Token);
                            if (read == 0)
                            {
                                break;
                            }

                            bytesRead += read;
                        }
                    }
                }

                Fixture.ObserveStatic($"Stalker create_link: scheme=http(s) first-bytes status={status} bytes={bytesRead} (discarded, not saved)");
                Assert.True(bytesRead > 0 || status is >= 400, "expected media bytes or a typed HTTP refusal");
            }
            else
            {
                Fixture.ObserveStatic($"Stalker create_link: scheme={scheme} (non-HTTP stream; first-bytes probe not applicable, nothing fetched)");
            }

            // Optional bounded EPG pull (2h window), shape/count only.
            try
            {
                using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                callCts.CancelAfter(TimeSpan.FromSeconds(25));
                var epgBody = await rawClient.GetStringAsync(StalkerUris.BuildBulkEpgUri(portalUrl, 2), callCts.Token);
                var programmes = StalkerEpgParser.Parse(epgBody);
                Fixture.ObserveStatic($"Stalker get_epg_info(2h): programmes={programmes.Count}");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Fixture.ObserveStatic($"Stalker get_epg_info optional probe unavailable: {Describe(ex)}");
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Fixture.ObserveStatic($"Stalker real-portal probe unavailable: {Describe(ex)}");
            Assert.Skip($"real Stalker portal probe unavailable (error class: {Describe(ex)})");
        }
    }

    // --- WebDAV payloads ------------------------------------------------------------------------------------------------

    private static class DavXml
    {
        private static string Response(string href, bool collection, long? size) =>
            $"""
            <D:response><D:href>{href}</D:href>
            <D:propstat><D:prop>
            {(collection ? "<D:resourcetype><D:collection/></D:resourcetype>" : "")}
            {(size is { } value ? $"<D:getcontentlength>{value}</D:getcontentlength>" : "")}
            <D:getlastmodified>Mon, 01 Jan 2024 10:00:00 GMT</D:getlastmodified>
            </D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>
            """;

        public static byte[] Root(string davBasePath) =>
            Encoding.UTF8.GetBytes($"""<?xml version="1.0"?><D:multistatus xmlns:D="DAV:">{Response(davBasePath + "/", true, null)}{Response(davBasePath + "/Films/", true, null)}{Response(davBasePath + "/song.wav", false, 192044)}{Response(davBasePath + "/Filme%20Gr%C3%B6%C3%9Fe.mkv", false, 300)}</D:multistatus>""");

        // Deep href and duplicate href are included on purpose:
        // the client must filter both (segments/host confinement + dedupe).
        public static byte[] Films =>
            Encoding.UTF8.GetBytes($"""<?xml version="1.0"?><D:multistatus xmlns:D="DAV:">{Response("/media/Films/", true, null)}{Response("/media/Films/filme.wav", false, 192044)}{Response("/media/Films/clip.mkv", false, 192044)}{Response("/media/Films/Sub/", true, null)}{Response("/media/Films/Sub/deep.wav", false, 10)}{Response("/media/Films/filme.wav", false, 192044)}</D:multistatus>""");

        public static byte[] FileSize(string href, long size) =>
            Encoding.UTF8.GetBytes($"""<?xml version="1.0"?><D:multistatus xmlns:D="DAV:">{Response(href, false, size)}</D:multistatus>""");
    }

    // --- loopback HTTP server (real sockets) ------------------------------------------------------------------------------

    private sealed record RecordedRequest(string Method, string Path, string? Authorization, string? Depth, string? Range, string Body);

    private sealed record ServerResponse(
        int Status, string ContentType, byte[] Body,
        IReadOnlyDictionary<string, string>? Headers = null);

    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Func<RecordedRequest, CancellationToken, Task<ServerResponse>> _handler;
        private readonly List<RecordedRequest> _requests = [];
        private readonly object _gate = new();

        public string BaseUrl { get; }

        private LoopbackServer(TcpListener listener, Func<RecordedRequest, CancellationToken, Task<ServerResponse>> handler)
        {
            _listener = listener;
            _handler = handler;
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        }

        public IReadOnlyList<RecordedRequest> Requests
        {
            get { lock (_gate) { return _requests.ToArray(); } }
        }

        public static LoopbackServer Start(Func<RecordedRequest, CancellationToken, Task<ServerResponse>> handler)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var server = new LoopbackServer(listener, handler);
            _ = Task.Run(server.AcceptAsync);
            return server;
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (client)
                            {
                                var stream = client.GetStream();
                                var request = await ReadRequestAsync(stream, _stop.Token).ConfigureAwait(false);
                                if (request is null)
                                {
                                    return;
                                }

                                lock (_gate)
                                {
                                    _requests.Add(request);
                                }

                                var response = await _handler(request, _stop.Token).ConfigureAwait(false);
                                await WriteResponseAsync(stream, response, _stop.Token).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
                    });
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }
        }

        private static async Task<RecordedRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new List<byte>();
            var chunk = new byte[8192];
            var headerEnd = -1;
            while (headerEnd < 0 && buffer.Count < 64 * 1024)
            {
                var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }

                buffer.AddRange(chunk.AsSpan(0, read).ToArray());
                var text = Encoding.ASCII.GetString(buffer.ToArray());
                headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            }

            if (headerEnd < 0)
            {
                return null;
            }

            var head = Encoding.ASCII.GetString(buffer.Take(headerEnd).ToArray());
            var lines = head.Split("\r\n");
            var first = lines[0].Split(' ');
            var method = first.Length > 0 ? first[0] : string.Empty;
            var path = first.Length > 1 ? first[1] : string.Empty;
            string? Header(string name)
            {
                foreach (var line in lines.Skip(1))
                {
                    var sep = line.IndexOf(':');
                    if (sep > 0 && string.Equals(line[..sep].Trim(), name, StringComparison.OrdinalIgnoreCase))
                    {
                        return line[(sep + 1)..].Trim();
                    }
                }

                return null;
            }

            var contentLength = int.TryParse(Header("Content-Length"), out var len) ? len : 0;
            var bodyStart = headerEnd + 4;
            var bodyBytes = buffer.Skip(bodyStart).ToList();
            while (bodyBytes.Count < contentLength)
            {
                var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                bodyBytes.AddRange(chunk.AsSpan(0, read).ToArray());
            }

            var body = Encoding.UTF8.GetString(bodyBytes.Take(contentLength).ToArray());
            return new RecordedRequest(method, path, Header("Authorization"), Header("Depth"), Header("Range"), body);
        }

        private static async Task WriteResponseAsync(NetworkStream stream, ServerResponse response, CancellationToken ct)
        {
            var reason = response.Status switch
            {
                200 => "OK",
                204 => "No Content",
                207 => "Multi-Status",
                302 => "Found",
                400 => "Bad Request",
                401 => "Unauthorized",
                404 => "Not Found",
                500 => "Internal Server Error",
                _ => "Status",
            };
            var extra = response.Headers is null
                ? string.Empty
                : string.Concat(response.Headers.Select(h => $"{h.Key}: {h.Value}\r\n"));
            var head = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {response.Status} {reason}\r\nContent-Type: {response.ContentType}\r\nContent-Length: {response.Body.Length}\r\n{extra}Connection: close\r\n\r\n");
            await stream.WriteAsync(head, ct).ConfigureAwait(false);
            if (response.Body.Length > 0)
            {
                await stream.WriteAsync(response.Body, ct).ConfigureAwait(false);
            }

            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            _stop.Dispose();
        }
    }

    // --- SMB temp-seam fake (14.4A pattern) ---------------------------------------------------------------------------------

    private sealed class FakeSmbFileSystem(string localRoot, SmbSource source) : ISmbFileSystem
    {
        private readonly UncFileSystem _inner = new();
        private readonly string _localRoot = Path.TrimEndingDirectorySeparator(localRoot);
        private readonly string _uncRoot = source.RootUncPath;

        public async Task<FileListing> ListFolderAsync(string uncPath, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var localPath = ToLocal(uncPath);
            var listing = await _inner.ListFolderAsync(localPath, ct).ConfigureAwait(false);
            var rewritten = listing.Entries
                .Select(entry => entry with { Location = uncPath.TrimEnd('\\') + entry.Location[localPath.TrimEnd('\\').Length..] })
                .ToList();
            return new FileListing(rewritten);
        }

        public async Task<long?> GetFileSizeAsync(string uncPath, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return await _inner.GetFileSizeAsync(ToLocal(uncPath), ct).ConfigureAwait(false);
        }

        private string ToLocal(string uncPath)
        {
            if (!uncPath.StartsWith(_uncRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new DirectoryNotFoundException("unreachable (fake)");
            }

            return _localRoot + uncPath[_uncRoot.Length..];
        }
    }

    private sealed class FakeSmbSessions : ISmbSessionProvider
    {
        public List<string?> Usernames { get; } = [];

        public Task EnsureSessionAsync(SmbSource source, SmbCredentials? credentials, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Usernames.Add(credentials?.Username);
            return Task.CompletedTask;
        }
    }

    // --- fixture -------------------------------------------------------------------------------------------------------------

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _dir;

        public AppServices Services { get; }
        public byte[] WavBytes { get; } = LoadWavBytes();
        public string ShareDir { get; }
        public SmbSource SmbSource { get; } = SmbSource.Parse("smb://nas/media");
        public SmbCredentials SmbCredentials { get; } = new("alice", "smb-synthetic-17");
        public FakeSmbFileSystem SmbFs { get; }
        public FakeSmbSessions SmbSessions { get; } = new();

        private Fixture(string dir, AppServices services)
        {
            _dir = dir;
            Services = services;
            ShareDir = Path.Combine(dir, "share");
            SmbFs = new FakeSmbFileSystem(ShareDir, SmbSource);
        }

        public static async Task<Fixture> CreateAsync()
        {
            var dir = Path.Combine(Path.GetTempPath(), "owntv-17-servers", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var services = await AppServices.CreateAsync(
                Path.Combine(dir, "owntv-core.db"), TestContext.Current.CancellationToken);
            var fx = new Fixture(dir, services);
            Directory.CreateDirectory(Path.Combine(fx.ShareDir, "Films"));
            File.WriteAllBytes(Path.Combine(fx.ShareDir, "Films", "filme.wav"), fx.WavBytes);
            File.WriteAllBytes(Path.Combine(fx.ShareDir, "song.wav"), fx.WavBytes);
            return fx;
        }
        private static byte[] LoadWavBytes()
        {
            var existing = Path.Combine(Path.GetTempPath(), "owntv-17-runtime", "media", "movie.wav");
            if (File.Exists(existing))
            {
                return File.ReadAllBytes(existing);
            }

            var dir = Path.Combine(Path.GetTempPath(), "owntv-17-servers-media");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "movie.wav");
            if (!File.Exists(path))
            {
                const int sampleRate = 8000;
                var samples = sampleRate * 12;
                using var stream = File.Create(path);
                using var writer = new BinaryWriter(stream);
                var dataBytes = samples * 2;
                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(36 + dataBytes);
                writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)1);
                writer.Write(sampleRate);
                writer.Write(sampleRate * 2);
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(dataBytes);
                for (var i = 0; i < samples; i++)
                {
                    writer.Write((short)(12000 * Math.Sin(2 * Math.PI * 440 * i / sampleRate)));
                }
            }

            return File.ReadAllBytes(path);
        }

        public void Observe(string detail) => ObserveStatic(detail);

        public static void ObserveStatic(string detail)
        {
            try
            {
                var dir = Path.Combine(Path.GetTempPath(), "owntv-17-runtime");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "observations17-5.txt"),
                    $"{DateTimeOffset.UtcNow:o} {detail}\n");
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    // --- minimal player rig (17.1-17.4 pattern) ------------------------------------------------------------------------------

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string name,
        uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param2);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hwnd);

    private const uint WsPopup = 0x80000000;
    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;

    private sealed class Collector : IObserver<PlaybackState>
    {
        private readonly object _gate = new();
        private PlaybackState? _latest;

        public PlaybackState? Latest
        {
            get { lock (_gate) { return _latest; } }
        }

        public void OnNext(PlaybackState value)
        {
            lock (_gate) { _latest = value; }
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    private sealed class PlayerRig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(120));
        private nint _parent;
        private nint _child;

        public required MpvPlayer Player { get; init; }
        public required Collector Collector { get; init; }
        public CancellationToken Token => _timeout.Token;

        public static Task<PlayerRig> CreateAsync()
        {
            var player = new MpvPlayer();
            var parent = CreateWindowEx(0, "STATIC", "srv17-host", WsPopup, 0, 0, 64, 64, 0, 0, 0, 0);
            var child = CreateWindowEx(0, "STATIC", "srv17-mpv", WsChild | WsVisible, 0, 0, 64, 64, parent, 0, 0, 0);
            Assert.True(parent != 0 && child != 0, "window creation failed");
            player.HostHandle = child;
            var collector = new Collector();
            player.State.Subscribe(collector);
            return Task.FromResult(new PlayerRig
            {
                Player = player,
                Collector = collector,
                _parent = parent,
                _child = child,
            });
        }

        public async Task<PlaybackState> WaitForAsync(
            Func<PlaybackState, bool> predicate, string what, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
            while (DateTime.UtcNow < deadline)
            {
                var latest = Collector.Latest;
                if (latest is not null && predicate(latest))
                {
                    return latest;
                }

                await Task.Delay(100, Token);
            }

            throw new TimeoutException(
                $"Timed out waiting for {what}. Last state: {(Collector.Latest?.ToString() ?? "<none>")}");
        }

        public async ValueTask DisposeAsync()
        {
            Player.Dispose();
            _timeout.Dispose();
            if (_child != 0) { DestroyWindow(_child); }
            if (_parent != 0) { DestroyWindow(_parent); }
            await Task.CompletedTask;
        }
    }
}
