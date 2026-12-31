using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OwnTV.Application.Ports;
using OwnTV.Core.Domain;
using OwnTV.Core.Playback;
using OwnTV.Core.Ports;
using OwnTV.Player.Mpv;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Phase 17.3 runtime validation (integrated-services seam, like 17.2): a synthetic VOD
/// catalog seeded through the real M3U VOD importer into an isolated temp DB, plus the
/// established <c>IVodWriter</c> fixture seam for metadata the M3U collector legitimately
/// does not produce (year/rating/duration/plot/backdrop). Artwork is served from loopback
/// HTTP; movie/episode playback runs through the real mpv player over loopback media with
/// headers observed at the server. No real DB, streams, portals or credentials.
/// </summary>
public sealed class VodRuntimeTests
{
    private static readonly string LongTitle = "The Very Long Title " + new string('x', 240);

    [Fact]
    public async Task SeededCatalog_SearchSortDetailsAndEpisodes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        var importWatch = Stopwatch.StartNew();
        var result = await fx.Services.PlaylistImporter.ImportVodAsync(
            new VodImportRequest("Synthetic17Vod", VodKind.Movie, ReplaceExisting: true)
            {
                Content = new MemoryStream(Encoding.UTF8.GetBytes(fx.Playlist())),
            }, ct);
        importWatch.Stop();
        Assert.Equal(5, result.Titles); // 3 movies + 2 series
        Assert.Equal(4, result.Episodes); // 3 Gamma Show + 1 Delta Standalone
        Assert.Equal(3, result.Categories); // Films, Drama, Series
        fx.Observe($"m3u vod import titles=5 episodes=4 in {importWatch.ElapsedMilliseconds}ms");

        var vod = fx.Services.VodQuery;

        // --- categories -----------------------------------------------------------------------
        var movieCategories = await vod.ListCategoriesAsync(VodKind.Movie, ct: ct);
        Assert.Contains(movieCategories, c => c.Name == "Films" && c.Count == 2);
        Assert.Contains(movieCategories, c => c.Name == "Drama" && c.Count == 1);
        var seriesCategories = await vod.ListCategoriesAsync(VodKind.Series, ct: ct);
        Assert.Contains(seriesCategories, c => c.Name == "Series" && c.Count == 2);

        // --- listing, category filter, search (incl. no-hit), counts --------------------------
        var allMovies = await vod.ListAsync(new VodFilter(VodKind.Movie), ct);
        Assert.Equal(3, allMovies.Count);
        // The live entry in the playlist was ignored by the VOD-only import.
        Assert.DoesNotContain(allMovies, t => t.Name.Contains("Live News", StringComparison.Ordinal));

        var films = await vod.ListAsync(new VodFilter(VodKind.Movie, Category: "Films"), ct);
        Assert.Equal(2, films.Count);

        var alphaHit = await vod.ListAsync(new VodFilter(VodKind.Movie, Search: "alpha"), ct);
        Assert.Single(alphaHit);
        Assert.Equal("alpha film", alphaHit[0].Name, ignoreCase: true);

        // Substring search inside a word (folded-LIKE path, category-scoped default).
        var midWord = await vod.ListAsync(new VodFilter(VodKind.Movie, Category: "Films", Search: "ph"), ct);
        Assert.Single(midWord);

        // Global search (All categories) runs the FTS prefix path.
        var globalHit = await vod.ListAsync(
            new VodFilter(VodKind.Movie, Search: "alp", GlobalSearch: true), ct);
        Assert.Single(globalHit);

        var noHit = await vod.ListAsync(new VodFilter(VodKind.Movie, Search: "zzzznope"), ct);
        Assert.Empty(noHit);
        Assert.Equal(0, await vod.CountAsync(VodKind.Movie, "", "zzzznope", ct: ct));
        Assert.Equal(3, await vod.CountAsync(VodKind.Movie, "", "", ct: ct));
        Assert.Equal(2, await vod.CountAsync(VodKind.Movie, "Films", "", ct: ct));

        // --- sorting ---------------------------------------------------------------------------
        var byName = await vod.ListAsync(new VodFilter(VodKind.Movie, Sort: VodSort.Name), ct);
        Assert.Equal("alpha film", byName[0].Name, ignoreCase: true);
        Assert.Equal(260, byName[1].Name.Length);
        Assert.Equal("Zulu Film", byName[2].Name);

        // All M3U-imported movies have null rating/added: Rating falls back to the name
        // tiebreak, so its order equals Name order; Provider/Added return the same set
        // deterministically (exact order is hash/insertion defined, not asserted).
        var byRating = await vod.ListAsync(new VodFilter(VodKind.Movie, Sort: VodSort.Rating), ct);
        Assert.Equal(byName.Select(t => t.Name).ToArray(), byRating.Select(t => t.Name).ToArray());
        foreach (var sort in new[] { VodSort.Provider, VodSort.Added })
        {
            var first = await vod.ListAsync(new VodFilter(VodKind.Movie, Sort: sort), ct);
            var second = await vod.ListAsync(new VodFilter(VodKind.Movie, Sort: sort), ct);
            Assert.Equal(
                byName.Select(t => t.Key.Value).OrderBy(k => k, StringComparer.Ordinal).ToArray(),
                first.Select(t => t.Key.Value).OrderBy(k => k, StringComparer.Ordinal).ToArray());
            Assert.Equal(first.Select(t => t.Name).ToArray(), second.Select(t => t.Name).ToArray());
        }

        fx.Observe($"search/sort ok: name order = [{string.Join(", ", byName.Select(t => t.Name.Length > 30 ? t.Name[..30] + "..." : t.Name))}]");

        // --- movie detail + metadata present/absent ---------------------------------------------
        var zulu = allMovies.First(t => t.Name == "Zulu Film");
        var zuluDetail = await vod.GetAsync(zulu.Key, ct);
        Assert.NotNull(zuluDetail);
        Assert.Equal($"{fx.Media.BaseUrl}/posters/zulu.png", zuluDetail.PosterUrl);
        Assert.Equal("Films", zuluDetail.CategoryName);
        Assert.Contains("/movie-zulu.wav", zuluDetail.StreamUrl, StringComparison.Ordinal);

        var alpha = allMovies.First(t => string.Equals(t.Name, "alpha film", StringComparison.OrdinalIgnoreCase));
        var alphaDetail = await vod.GetAsync(alpha.Key, ct);
        Assert.NotNull(alphaDetail);
        Assert.Null(alphaDetail.PosterUrl); // no tvg-logo in the playlist entry
        Assert.Null(alphaDetail.BackdropUrl);
        Assert.Null(alphaDetail.Year); // the M3U collector legitimately leaves these null
        Assert.Null(alphaDetail.Rating);
        Assert.Null(alphaDetail.DurationSecs);
        Assert.Null(alphaDetail.Plot);

        var longDetail = await vod.GetAsync(allMovies.First(t => t.Name == LongTitle).Key, ct);
        Assert.NotNull(longDetail);
        Assert.Equal(260, longDetail.Name.Length); // long titles survive import + read intact

        Assert.Null(await vod.GetAsync(new VodKey(zulu.Key.SourceId, "m:does-not-exist"), ct));

        // --- artwork over loopback: present serves bytes, missing 404s without breaking reads --
        using (var http = new HttpClient())
        {
            var ok = await http.GetAsync(zuluDetail.PosterUrl, ct);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            var png = await ok.Content.ReadAsByteArrayAsync(ct);
            Assert.True(png.Length > 8 && png[0] == 0x89 && png[1] == (byte)'P', "expected PNG bytes");

            var missing = await http.GetAsync($"{fx.Media.BaseUrl}/posters/missing.png", ct);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        // --- series detail + episodes -------------------------------------------------------------
        var series = await vod.ListAsync(new VodFilter(VodKind.Series, Sort: VodSort.Name), ct);
        Assert.Equal(2, series.Count);
        var gamma = series.First(t => t.Name == "Gamma Show");
        var gammaDetail = await vod.GetAsync(gamma.Key, ct);
        Assert.NotNull(gammaDetail);
        Assert.Equal(VodKind.Series, gammaDetail.Kind);
        Assert.Equal(string.Empty, gammaDetail.StreamUrl); // series rows carry no stream URL

        // Playlist deliberately lists S01E02 before S01E01: reads are season/episode ordered.
        var gammaEpisodes = await vod.ListEpisodesAsync(gamma.Key, ct);
        Assert.Equal(3, gammaEpisodes.Count);
        Assert.Equal((1, 1), (gammaEpisodes[0].SeasonNumber, gammaEpisodes[0].EpisodeNumber));
        Assert.Equal((1, 2), (gammaEpisodes[1].SeasonNumber, gammaEpisodes[1].EpisodeNumber));
        Assert.Equal((2, 1), (gammaEpisodes[2].SeasonNumber, gammaEpisodes[2].EpisodeNumber));
        Assert.Equal(gamma.Key, gammaEpisodes[0].SeriesKey);
        Assert.Null(gammaEpisodes[0].DurationSecs); // M3U episodes carry no duration
        Assert.Null(gammaEpisodes[0].Plot);
        Assert.Equal($"{fx.Media.BaseUrl}/posters/pilot.png", gammaEpisodes[0].StillUrl);
        Assert.Null(gammaEpisodes[1].StillUrl); // entry without tvg-logo

        // The application service applies EpisodeOrder sorting on top of the same rows.
        var viaService = await fx.Services.VodLibrary.ListEpisodesAsync(gamma.Key, ct);
        Assert.Equal(
            gammaEpisodes.Select(e => e.NativeId).ToArray(),
            viaService.Select(e => e.NativeId).ToArray());

        var pilot = await vod.GetEpisodeAsync(gammaEpisodes[0].NativeId, ct);
        Assert.NotNull(pilot);
        Assert.Contains("Pilot", pilot.Name, StringComparison.Ordinal);
        Assert.Contains("/ep-pilot.wav", pilot.StreamUrl, StringComparison.Ordinal);

        // Series entry whose name matches no SxxExx pattern: the collector falls back to
        // season 1 with a sequential episode number (however the parser legitimately
        // produces it) instead of dropping the episode.
        var delta = series.First(t => t.Name == "Delta Standalone");
        var deltaEpisodes = await vod.ListEpisodesAsync(delta.Key, ct);
        var only = Assert.Single(deltaEpisodes);
        Assert.Equal((1, 1), (only.SeasonNumber, only.EpisodeNumber));
        Assert.Null(only.DurationSecs);

        fx.Observe($"episodes ok: gamma=3 ordered, delta fallback=(S{only.SeasonNumber}E{only.EpisodeNumber}) duration=null");
    }

    [Fact]
    public async Task WriterSeam_RichMetadataSortingEmptySeriesAndUnnumberedEpisode()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();

        // A second source exists via a real (minimal) M3U import; the writer seam — the same
        // one every importer promotes through — then replaces its catalog with rich rows.
        await fx.Services.PlaylistImporter.ImportVodAsync(
            new VodImportRequest("Writer17Src", VodKind.Movie, ReplaceExisting: true)
            {
                Content = new MemoryStream(Encoding.UTF8.GetBytes(
                    "#EXTM3U\n#EXTINF:-1 type=\"vod\" group-title=\"Films\",Dummy\n" +
                    $"{fx.Media.BaseUrl}/dummy.wav\n")),
            }, ct);
        var sources = await fx.Services.Sources.ListAsync(ct);
        var sourceId = sources.First(s => s.Name == "Writer17Src").Id;

        VodTitle Rich(string id, string name, double? rating, long addedAt, string? poster) => new(
            new VodKey(sourceId, id), VodKind.Movie, name, "Films",
            $"{fx.Media.BaseUrl}/rich-{id}.wav",
            PosterUrl: poster,
            BackdropUrl: poster is null ? null : poster.Replace("rich", "rich-backdrop", StringComparison.Ordinal),
            Year: 2021, Rating: rating, DurationSecs: 5400,
            Plot: $"Plot of {name}", GenresJson: "[\"Drama\"]",
            AddedAtMs: addedAt, ProviderName: "Writer17Src");

        var titles = new[]
        {
            Rich("m:rich", "Rich Movie", 8.5, 1000, $"{fx.Media.BaseUrl}/posters/rich.png"),
            Rich("m:second", "Second Rich", 7.0, 3000, $"{fx.Media.BaseUrl}/posters/missing.png"),
            Rich("m:third", "Third Rich", null, 2000, null),
            new VodTitle(new VodKey(sourceId, "s:empty"), VodKind.Series, "Empty Series", "Series",
                string.Empty, ProviderName: "Writer17Src"),
            new VodTitle(new VodKey(sourceId, "s:specials"), VodKind.Series, "Specials Show", "Series",
                $"{fx.Media.BaseUrl}/posters/specials.png", ProviderName: "Writer17Src"),
        };
        var episodes = new[]
        {
            new VodEpisode("e:special", new VodKey(sourceId, "s:specials"), 0, 1, "Special Feature",
                $"{fx.Media.BaseUrl}/ep-special.wav"),
            new VodEpisode("e:pilot", new VodKey(sourceId, "s:specials"), 1, 1, "Regular Pilot",
                $"{fx.Media.BaseUrl}/ep-regular.wav", DurationSecs: 2700),
            // Unnumbered episode inside a regular season (EpisodeNumber 0), as specials/
            // unnumbered content arrives from provider catalogs.
            new VodEpisode("e:unnumbered", new VodKey(sourceId, "s:specials"), 1, 0, "Unnumbered Episode",
                $"{fx.Media.BaseUrl}/ep-unnumbered.wav"),
        };
        var written = await fx.Services.VodWriter.ReplaceSourceAsync(
            sourceId, "Writer17Src", titles, episodes, ct);
        Assert.Equal(5, written.Titles);
        Assert.Equal(3, written.Episodes);

        var vod = fx.Services.VodQuery;

        // Rich metadata round-trips exactly through the detail read.
        var rich = await vod.GetAsync(new VodKey(sourceId, "m:rich"), ct);
        Assert.NotNull(rich);
        Assert.Equal(2021, rich.Year);
        Assert.Equal(8.5, rich.Rating);
        Assert.Equal(5400, rich.DurationSecs);
        Assert.Equal("Plot of Rich Movie", rich.Plot);
        Assert.Equal("[\"Drama\"]", rich.GenresJson);
        Assert.Equal($"{fx.Media.BaseUrl}/posters/rich-backdrop.png", rich.BackdropUrl);

        // Present artwork serves PNG bytes over loopback; the missing-artwork title still
        // loads normally (its PosterUrl simply 404s at fetch time — view fallback territory).
        using (var http = new HttpClient())
        {
            Assert.Equal(HttpStatusCode.OK,
                (await http.GetAsync(rich.PosterUrl!, ct)).StatusCode);
            var second = await vod.GetAsync(new VodKey(sourceId, "m:second"), ct);
            Assert.NotNull(second);
            Assert.Equal(HttpStatusCode.NotFound,
                (await http.GetAsync(second.PosterUrl!, ct)).StatusCode);
        }

        // Real Rating/Added orderings over distinct values (null rating sorts last as 0).
        var byRating = await vod.ListAsync(new VodFilter(VodKind.Movie, Sort: VodSort.Rating), ct);
        Assert.Equal(new[] { "Rich Movie", "Second Rich", "Third Rich" },
            byRating.Select(t => t.Name).ToArray());
        var byAdded = await vod.ListAsync(new VodFilter(VodKind.Movie, Sort: VodSort.Added), ct);
        Assert.Equal(new[] { "Second Rich", "Third Rich", "Rich Movie" },
            byAdded.Select(t => t.Name).ToArray());

        // Series with no synced episodes: empty list, no crash (pre-sync state).
        var emptyKey = new VodKey(sourceId, "s:empty");
        Assert.NotNull(await vod.GetAsync(emptyKey, ct));
        Assert.Empty(await vod.ListEpisodesAsync(emptyKey, ct));
        Assert.Empty(await fx.Services.VodLibrary.ListEpisodesAsync(emptyKey, ct));

        // Specials (season 0) sort after regular seasons at the service seam
        // (EpisodeOrder), and the unnumbered S1 episode (number 0) sorts first in S1.
        var specialsKey = new VodKey(sourceId, "s:specials");
        var ordered = await fx.Services.VodLibrary.ListEpisodesAsync(specialsKey, ct);
        Assert.Equal(new[] { "Unnumbered Episode", "Regular Pilot", "Special Feature" },
            ordered.Select(e => e.Name).ToArray());
        Assert.Equal(0, ordered[0].EpisodeNumber);
        Assert.Equal(0, ordered[^1].SeasonNumber);
        Assert.Null(ordered[0].DurationSecs); // episode without duration
        Assert.Equal(2700, ordered[1].DurationSecs);

        fx.Observe("writer seam: rich metadata round-trip, rating/added sorts, empty series, specials-last order");
    }

    [Fact]
    public async Task MovieAndEpisode_PlaybackProgressHistoryFavoritesProfileIsolation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        await fx.SeedCatalogAsync(ct);

        var vod = fx.Services.VodQuery;
        var library = fx.Services.VodLibrary;
        var store = fx.Services.VodLibraryStore;
        var profile1 = fx.Services.CurrentProfile?.Id ?? 1;
        var profile2 = (await fx.Services.Profiles.CreateAsync("Second17Vod", isKids: false, null, ct)).Id;

        var alpha = (await vod.ListAsync(new VodFilter(VodKind.Movie, Search: "alpha"), ct)).Single();
        var gamma = (await vod.ListAsync(new VodFilter(VodKind.Series, Search: "gamma"), ct)).Single();
        var pilot = (await vod.ListEpisodesAsync(gamma.Key, ct)).First(e => e.EpisodeNumber == 1 && e.SeasonNumber == 1);
        var episodeItemKey = gamma.Key.Value + ":" + pilot.NativeId; // MainWindow convention

        await using var rig = await PlayerRig.CreateAsync();

        // --- movie playback over loopback, headers observed --------------------------------------
        await rig.Player.OpenAsync(new PlaybackRequest(
            alpha.StreamUrl, "OwnTV17Test/1.0", null, null, alpha.Name,
            IsLive: false, HttpHeaders: "X-Test: vod17"), rig.Token);
        var playing = await rig.WaitForAsync(
            s => s.Position >= TimeSpan.FromSeconds(10.2) && s.Error is null,
            "movie playing past the 10s resume threshold", TimeSpan.FromSeconds(30));
        var positionMs = (long)playing.Position.TotalMilliseconds;
        var durationMs = (long)playing.Duration.TotalMilliseconds;
        Assert.True(durationMs > 0, $"player reported no duration: {playing}");
        Assert.Contains(fx.Media.Requests, r =>
            r.Path.Contains("movie-alpha.wav", StringComparison.Ordinal) &&
            r.UserAgent.Contains("OwnTV17Test/1.0", StringComparison.Ordinal) &&
            r.TestHeader == "vod17");

        // View-equivalent persistence captured from the live player snapshot.
        await library.SaveProgressAsync(alpha.Key.Value, positionMs, durationMs, profile1, ct);
        await library.RecordHistoryAsync(alpha, profile1, ct);
        await library.SetFavoriteAsync(alpha, true, profile1, ct);
        await rig.Player.StopAsync(rig.Token);

        var saved = await store.GetProgressAsync(profile1, alpha.Key.Value, ct);
        Assert.NotNull(saved);
        Assert.Equal(positionMs, saved.PositionMs);
        Assert.Equal(durationMs, saved.DurationMs);
        Assert.True(await library.GetResumeSecondsAsync(alpha.Key.Value, profile1, ct) >= 10,
            "resume seconds must clear the 10s rule for a >=10.2s position");

        Assert.Contains(await store.ListHistoryAsync(profile1, VodKind.Movie, 100, ct), k => k == alpha.Key.Value);
        Assert.True(await library.IsFavoriteAsync(alpha.Key, profile1, ct));

        // --- episode playback (brief) + series history/favorite -----------------------------------
        await rig.Player.OpenAsync(new PlaybackRequest(
            pilot.StreamUrl, "OwnTV17Test/1.0", null, null, pilot.Name,
            IsLive: false, HttpHeaders: "X-Test: vod17"), rig.Token);
        var epPlaying = await rig.WaitForAsync(
            s => s.Position >= TimeSpan.FromSeconds(0.2) && s.Error is null,
            "episode playing", TimeSpan.FromSeconds(25));
        Assert.Contains(fx.Media.Requests, r => r.Path.Contains("ep-pilot.wav", StringComparison.Ordinal));
        await library.SaveProgressAsync(episodeItemKey,
            Math.Max(1, (long)epPlaying.Position.TotalMilliseconds),
            Math.Max(1, (long)epPlaying.Duration.TotalMilliseconds), profile1, ct);
        await library.RecordHistoryAsync(gamma, profile1, ct);
        await library.SetFavoriteAsync(gamma, true, profile1, ct);
        await rig.Player.StopAsync(rig.Token);
        Assert.NotNull(await store.GetProgressAsync(profile1, episodeItemKey, ct));
        Assert.Contains(await store.ListHistoryAsync(profile1, VodKind.Series, 100, ct), k => k == gamma.Key.Value);

        // --- resume: reopening the movie at the saved seconds seeks to the live edge -------------
        var resumeSeconds = await library.GetResumeSecondsAsync(alpha.Key.Value, profile1, ct);
        await rig.Player.OpenAsync(new PlaybackRequest(
            alpha.StreamUrl, "OwnTV17Test/1.0", null, resumeSeconds, alpha.Name,
            IsLive: false, HttpHeaders: "X-Test: vod17"), rig.Token);
        await rig.WaitForAsync(s => s.Position >= TimeSpan.FromSeconds(9.5) && s.Error is null,
            "resumed movie near saved position", TimeSpan.FromSeconds(25));
        await rig.Player.StopAsync(rig.Token);
        fx.Observe($"playback: movie pos={positionMs}ms dur={durationMs}ms resume={resumeSeconds}s; episode+history+favorite recorded");

        // --- profile isolation: profile2 sees none of profile1's state -----------------------------
        Assert.Null(await store.GetProgressAsync(profile2, alpha.Key.Value, ct));
        Assert.Null(await store.GetProgressAsync(profile2, episodeItemKey, ct));
        Assert.Empty(await store.ListHistoryAsync(profile2, VodKind.Movie, 100, ct));
        Assert.Empty(await store.ListHistoryAsync(profile2, VodKind.Series, 100, ct));
        Assert.False(await library.IsFavoriteAsync(alpha.Key, profile2, ct));
        Assert.Equal(0, await library.GetResumeSecondsAsync(alpha.Key.Value, profile2, ct));

        // Service-level profile switch: the merged snapshot follows the active profile.
        library.ProfileId = profile2;
        var snapshotP2 = await library.LoadAsync(VodKind.Movie, "", "", VodSort.Name, ct);
        Assert.DoesNotContain(snapshotP2.Favorites, k => k == alpha.Key.Value);
        Assert.False(snapshotP2.Progress.ContainsKey(alpha.Key.Value));
        library.ProfileId = profile1;
        var snapshotP1 = await library.LoadAsync(VodKind.Movie, "", "", VodSort.Name, ct);
        Assert.Contains(alpha.Key.Value, snapshotP1.Favorites);
        Assert.True(snapshotP1.Progress[alpha.Key.Value].PositionMs >= 10_000);

        // Favorites toggle off (profile1) is honored by list + special-category query.
        await library.SetFavoriteAsync(alpha, false, profile1, ct);
        Assert.False(await library.IsFavoriteAsync(alpha.Key, profile1, ct));
        var favoritesOnly = await vod.ListAsync(
            new VodFilter(VodKind.Movie, Category: VodCategoryKeys.Favorites, ProfileId: profile1), ct);
        Assert.DoesNotContain(favoritesOnly, t => t.Key == alpha.Key);

        // --- natural-end regression (cheap, view pattern): ReachedEnd clears progress --------------
        Assert.True(VodEndPolicy.ReachedEnd(durationMs, durationMs - 1000));
        Assert.False(VodEndPolicy.ReachedEnd(durationMs, 5000));
        Assert.False(VodEndPolicy.ReachedEnd(0, 999_999)); // unknown duration never "finished"
        if (VodEndPolicy.ReachedEnd(durationMs, durationMs - 1000))
        {
            await library.ClearProgressAsync(episodeItemKey, profile1, ct);
        }

        Assert.Null(await store.GetProgressAsync(profile1, episodeItemKey, ct));
        fx.Observe("profile isolation + favorites-only query + ReachedEnd clear verified");
    }

    [Fact]
    public async Task Reopen_SameTempDb_PreservesProgressHistoryFavorites()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fx = await Fixture.CreateAsync();
        await fx.SeedCatalogAsync(ct);

        var profile1 = fx.Services.CurrentProfile?.Id ?? 1;
        var alpha = (await fx.Services.VodQuery.ListAsync(
            new VodFilter(VodKind.Movie, Search: "alpha"), ct)).Single();
        await fx.Services.VodLibrary.SaveProgressAsync(alpha.Key.Value, 42_000, 120_000, profile1, ct);
        await fx.Services.VodLibrary.RecordHistoryAsync(alpha, profile1, ct);
        await fx.Services.VodLibrary.SetFavoriteAsync(alpha, true, profile1, ct);

        // New service instances over the same temp DB file (app-restart shape).
        var reopened = await fx.ReopenAsync(ct);
        var movies = await reopened.VodQuery.ListAsync(new VodFilter(VodKind.Movie), ct);
        Assert.Equal(3, movies.Count);

        var progress = await reopened.VodLibraryStore.GetProgressAsync(profile1, alpha.Key.Value, ct);
        Assert.NotNull(progress);
        Assert.Equal(42_000, progress.PositionMs);
        Assert.Equal(42, await reopened.VodLibrary.GetResumeSecondsAsync(alpha.Key.Value, profile1, ct));
        Assert.Contains(await reopened.VodLibraryStore.ListHistoryAsync(profile1, VodKind.Movie, 100, ct),
            k => k == alpha.Key.Value);
        Assert.True(await reopened.VodLibrary.IsFavoriteAsync(alpha.Key, profile1, ct));

        fx.Observe("reopen over same temp DB preserved catalog/progress/history/favorites");
    }

    // --- fixture ------------------------------------------------------------------------------------

    private sealed record MediaRequest(string Path, string UserAgent, string? TestHeader);

    private sealed class LoopbackServer : IAsyncDisposable
    {
        // 1x1 transparent PNG.
        private static readonly byte[] Png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=");

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<MediaRequest> _requests = [];
        private readonly object _gate = new();
        private readonly byte[] _wav;

        public string BaseUrl { get; }

        private LoopbackServer(TcpListener listener, byte[] wav)
        {
            _listener = listener;
            _wav = wav;
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        }

        public IReadOnlyList<MediaRequest> Requests
        {
            get { lock (_gate) { return _requests.ToArray(); } }
        }

        public static LoopbackServer Start(byte[] wav)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var server = new LoopbackServer(listener, wav);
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
                                var head = await ReadHeadersAsync(stream, _stop.Token).ConfigureAwait(false);
                                var path = PathOf(head);
                                lock (_gate)
                                {
                                    _requests.Add(new MediaRequest(
                                        path,
                                        HeaderValue(head, "User-Agent") ?? string.Empty,
                                        HeaderValue(head, "X-Test")));
                                }

                                if (path.Contains("missing", StringComparison.Ordinal))
                                {
                                    await WriteAsync(stream, 404, "Not Found", [], "text/plain", _stop.Token).ConfigureAwait(false);
                                }
                                else if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                                {
                                    await WriteAsync(stream, 200, "OK", Png, "image/png", _stop.Token).ConfigureAwait(false);
                                }
                                else
                                {
                                    await WriteAsync(stream, 200, "OK", _wav, "audio/wav", _stop.Token).ConfigureAwait(false);
                                }
                            }
                        }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
                    });
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }
        }

        private static async Task WriteAsync(NetworkStream stream, int status, string reason,
            byte[] body, string contentType, CancellationToken ct)
        {
            var headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, ct).ConfigureAwait(false);
            if (body.Length > 0)
            {
                await stream.WriteAsync(body, ct).ConfigureAwait(false);
            }

            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        private static string PathOf(string head)
        {
            var parts = head.Split('\n', 2)[0].Trim().Split(' ');
            return parts.Length >= 2 ? parts[1] : string.Empty;
        }

        private static string? HeaderValue(string headers, string name)
        {
            foreach (var line in headers.Split("\r\n"))
            {
                var sep = line.IndexOf(':');
                if (sep > 0 && string.Equals(line[..sep].Trim(), name, StringComparison.OrdinalIgnoreCase))
                {
                    return line[(sep + 1)..].Trim();
                }
            }

            return null;
        }

        private static async Task<string> ReadHeadersAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new byte[8192];
            var read = 0;
            while (read < buffer.Length)
            {
                var chunk = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
                if (chunk == 0)
                {
                    break;
                }

                read += chunk;
                var text = Encoding.ASCII.GetString(buffer, 0, read);
                if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    return text;
                }
            }

            return Encoding.ASCII.GetString(buffer, 0, read);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            _stop.Dispose();
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _dir;

        public AppServices Services { get; private set; }
        public required LoopbackServer Media { get; init; }
        public string DbPath => Path.Combine(_dir, "owntv-core.db");

        private Fixture(string dir, AppServices services)
        {
            _dir = dir;
            Services = services;
        }

        public string Playlist() => $"""
            #EXTM3U
            #EXTINF:-1 tvg-id="live-news" group-title="News",Live News Channel
            {Media.BaseUrl}/live.wav
            #EXTINF:-1 type="vod" tvg-logo="{Media.BaseUrl}/posters/zulu.png" group-title="Films",Zulu Film
            {Media.BaseUrl}/movie-zulu.wav
            #EXTINF:-1 type="vod" group-title="Films",alpha film
            {Media.BaseUrl}/movie-alpha.wav
            #EXTINF:-1 type="vod" group-title="Drama",{LongTitle}
            {Media.BaseUrl}/movie-long.wav
            #EXTINF:-1 type="series" group-title="Series",Gamma Show S01E02 - Second
            {Media.BaseUrl}/ep-second.wav
            #EXTINF:-1 type="series" tvg-logo="{Media.BaseUrl}/posters/pilot.png" group-title="Series",Gamma Show S01E01 - Pilot
            {Media.BaseUrl}/ep-pilot.wav
            #EXTINF:-1 type="series" group-title="Series",Gamma Show S02E01 - Return
            {Media.BaseUrl}/ep-return.wav
            #EXTINF:-1 type="series" group-title="Series",Delta Standalone
            {Media.BaseUrl}/ep-delta.wav
            """;

        public async Task SeedCatalogAsync(CancellationToken ct)
        {
            var result = await Services.PlaylistImporter.ImportVodAsync(
                new VodImportRequest("Synthetic17Vod", VodKind.Movie, ReplaceExisting: true)
                {
                    Content = new MemoryStream(Encoding.UTF8.GetBytes(Playlist())),
                }, ct);
            Assert.Equal(5, result.Titles);
            Assert.Equal(4, result.Episodes);
        }

        /// <summary>Disposes the current services and creates fresh instances over the same temp DB.</summary>
        public async Task<AppServices> ReopenAsync(CancellationToken ct)
        {
            await Services.DisposeAsync();
            Services = await AppServices.CreateAsync(DbPath, ct);
            return Services;
        }

        public static async Task<Fixture> CreateAsync()
        {
            var dir = Path.Combine(Path.GetTempPath(), "owntv-17-vod", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var media = LoopbackServer.Start(LoadWavBytes());
            var services = await AppServices.CreateAsync(
                Path.Combine(dir, "owntv-core.db"), TestContext.Current.CancellationToken);
            return new Fixture(dir, services) { Media = media };
        }

        private static byte[] LoadWavBytes()
        {
            var existing = Path.Combine(Path.GetTempPath(), "owntv-17-runtime", "media", "movie.wav");
            if (File.Exists(existing))
            {
                return File.ReadAllBytes(existing);
            }

            var dir = Path.Combine(Path.GetTempPath(), "owntv-17-vod-media");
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

        public void Observe(string detail)
        {
            try
            {
                var dir = Path.Combine(Path.GetTempPath(), "owntv-17-runtime");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "observations17-3.txt"),
                    $"{DateTimeOffset.UtcNow:o} {detail}\n");
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            await Media.DisposeAsync();
            await Services.DisposeAsync();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    // --- minimal player rig (17.1/17.2 Synthetic*Tests pattern) -------------------------------------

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
            var parent = CreateWindowEx(0, "STATIC", "vod17-host", WsPopup, 0, 0, 64, 64, 0, 0, 0, 0);
            var child = CreateWindowEx(0, "STATIC", "vod17-mpv", WsChild | WsVisible, 0, 0, 64, 64, parent, 0, 0, 0);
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
