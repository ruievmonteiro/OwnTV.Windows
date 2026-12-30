using System.Net;
using System.Text;
using System.Text.Json;
using OwnTV.Application.Files;
using OwnTV.Core.Domain;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Jellyfin catalog sync + progress pull (15.3) over a synthetic handler and temp DBs:
/// create/idempotent re-sync, strict pagination failure preserving the catalog, newer-wins
/// pull in both directions, tombstone suppression, kids exclusion, profile isolation and
/// cancellation leaving nothing promoted.
/// </summary>
public sealed class JellyfinCatalogSyncTests
{
    private const string Token = "jellyfin-sync-token";
    private static readonly long T2 = DateTimeOffset.Parse("2024-06-01T12:00:00Z").ToUnixTimeMilliseconds();

    private sealed class FakeCredentialStore : ICredentialStore
    {
        public Dictionary<string, string> Secrets { get; } = new(StringComparer.Ordinal);

        public Task SetAsync(string target, string? userName, string secret, CancellationToken ct)
        {
            Secrets[target] = secret;
            return Task.CompletedTask;
        }

        public Task<string?> GetAsync(string target, CancellationToken ct) =>
            Task.FromResult(Secrets.TryGetValue(target, out var secret) ? secret : null);

        public Task DeleteAsync(string target, CancellationToken ct)
        {
            Secrets.Remove(target);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeJellyfinHandler : HttpMessageHandler
    {
        public string Movie1Name { get; set; } = "Alpha Movie";
        public bool BrokenPagination { get; set; }
        public bool DelayItems { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (DelayItems && path == "/Items")
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            }

            var query = ParseQuery(request.RequestUri.Query);
            return (request.Method.Method, path) switch
            {
                ("GET", "/UserViews") => Json(new
                {
                    Items = new object[]
                    {
                        Library("lib-movies", "Movies", "movies"),
                        Library("lib-tv", "Shows", "tvshows"),
                    },
                    TotalRecordCount = 2,
                }),
                ("GET", "/Items") => Items(query),
                ("GET", "/Shows/show-1/Episodes") => Json(new
                {
                    Items = new object[]
                    {
                        Episode("ep-1", "Pilot", 1, 1),
                        Episode("ep-2", "Second", 1, 2),
                    },
                    TotalRecordCount = 2,
                }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }

        private HttpResponseMessage Items(Dictionary<string, string> query)
        {
            var parent = query.GetValueOrDefault("ParentId", string.Empty);
            var filters = query.GetValueOrDefault("Filters", string.Empty);
            var startIndex = int.TryParse(query.GetValueOrDefault("StartIndex"), out var start) ? start : 0;

            if (filters is "IsPlayed" or "IsResumable")
            {
                return Json(new
                {
                    Items = new object[]
                    {
                        Movie("m1", Movie1Name, posTicks: 1_200_000_000, played: false),
                        Episode("ep-1", "Pilot", 1, 1, posTicks: 0, played: true),
                    },
                    TotalRecordCount = 2,
                });
            }

            return parent switch
            {
                "lib-movies" => MoviesPage(startIndex),
                "lib-tv" => Json(new
                {
                    Items = new object[] { Show("show-1", "Gamma Series") },
                    TotalRecordCount = 1,
                }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }

        private HttpResponseMessage MoviesPage(int startIndex)
        {
            if (BrokenPagination)
            {
                return startIndex == 0
                    ? Json(new
                    {
                        Items = new object[] { Movie("m1", Movie1Name), Movie("m2", "Beta Movie") },
                        TotalRecordCount = 999,
                    })
                    : Json(new { Items = Array.Empty<object>(), TotalRecordCount = 999 });
            }

            return Json(new
            {
                Items = new object[] { Movie("m1", Movie1Name), Movie("m2", "Beta Movie") },
                TotalRecordCount = 2,
            });
        }

        private static object Library(string id, string name, string collectionType) => new
        {
            Id = id,
            Name = name,
            Type = "CollectionFolder",
            CollectionType = collectionType,
            IsFolder = true,
            MediaType = "",
        };

        private object Movie(string id, string name, long posTicks = 0, bool played = false) => new
        {
            Id = id,
            Name = name,
            Type = "Movie",
            MediaType = "Video",
            ProductionYear = 2024,
            CommunityRating = 8.5,
            RunTimeTicks = 6_000_000_000,
            Overview = "A plot.",
            UserData = new
            {
                PlaybackPositionTicks = posTicks,
                Played = played,
                LastPlayedDate = "2024-06-01T12:00:00Z",
            },
        };

        private static object Show(string id, string name) => new
        {
            Id = id,
            Name = name,
            Type = "Series",
            MediaType = "",
            IsFolder = true,
            RunTimeTicks = 3_600_000_000,
        };

        private static object Episode(string id, string name, int season, int episode, long posTicks = 0, bool played = false) => new
        {
            Id = id,
            Name = name,
            Type = "Episode",
            MediaType = "Video",
            IndexNumber = episode,
            ParentIndexNumber = season,
            SeriesId = "show-1",
            RunTimeTicks = 1_800_000_000,
            UserData = new
            {
                PlaybackPositionTicks = posTicks,
                Played = played,
                LastPlayedDate = "2024-06-01T12:00:00Z",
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
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required TempMobileDatabase Temp { get; init; }
        public required FakeJellyfinHandler Handler { get; init; }
        public required RemoteServerConfigService Configs { get; init; }
        public required JellyfinCatalogSyncer Syncer { get; init; }
        public required MobileVodLibraryStore LibraryStore { get; init; }
        public required long ProfileA { get; init; }
        public required long ProfileB { get; init; }
        public required long ProfileKids { get; init; }
        public required string ConfigIdA { get; init; }

        public async ValueTask DisposeAsync() => Temp.Dispose();

        public async Task<long> CountAsync(string sql, CancellationToken ct = default)
        {
            await using var connection = await Temp.Database.OpenAsync(ct);
            await using var command = connection.Command(sql);
            return Convert.ToInt64(await command.ExecuteScalarAsync(ct),
                System.Globalization.CultureInfo.InvariantCulture);
        }

        public static async Task<Fixture> CreateAsync()
        {
            var temp = await TempMobileDatabase.CreateAsync();
            var profileA = await SeedProfileAsync(temp.Database, "Profile A", isKids: false);
            var profileB = await SeedProfileAsync(temp.Database, "Profile B", isKids: false);
            var profileKids = await SeedProfileAsync(temp.Database, "Kids", isKids: true);

            var vault = new FakeCredentialStore();
            var configs = new RemoteServerConfigService(new MobileRemoteServerConfigStore(temp.Database), vault);
            var configA = await configs.CreateJellyfinAsync(
                profileA, "http://dav.test:8096", userId: "user-1", username: "alice",
                deviceId: "device-1", accessToken: Token, TestContext.Current.CancellationToken);

            var handler = new FakeJellyfinHandler();
            var http = new HttpClient(handler);
            return new Fixture
            {
                Temp = temp,
                Handler = handler,
                Configs = configs,
                Syncer = new JellyfinCatalogSyncer(
                    temp.Database, new JellyfinClient(http, http),
                    new MobileRemoteServerConfigStore(temp.Database), vault),
                LibraryStore = new MobileVodLibraryStore(temp.Database),
                ProfileA = profileA,
                ProfileB = profileB,
                ProfileKids = profileKids,
                ConfigIdA = configA.Id,
            };
        }

        private static async Task<long> SeedProfileAsync(MobileDatabase database, string name, bool isKids)
        {
            await using var connection = await database.OpenAsync();
            await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES($name,0,0,$kids,1) RETURNING id")
                .Bind("$name", name).Bind("$kids", isKids ? 1 : 0);
            return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    [Fact]
    public async Task Sync_CreatesMoviesSeriesEpisodes_WithStableIds()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;

        var result = await fixture.Syncer.SyncAsync(fixture.ProfileA, fixture.ConfigIdA, ct);

        Assert.Equal(2, result.Movies);
        Assert.Equal(1, result.Series);
        Assert.Equal(2, result.Episodes);
        Assert.Equal(2, await fixture.CountAsync("SELECT COUNT(*) FROM movies"));
        Assert.Equal(1, await fixture.CountAsync("SELECT COUNT(*) FROM series"));
        Assert.Equal(2, await fixture.CountAsync("SELECT COUNT(*) FROM episodes"));
        Assert.Equal(1, await fixture.CountAsync("SELECT COUNT(*) FROM seasons"));

        var key = await SingleStringAsync(fixture, "SELECT streamUrl FROM movies WHERE remoteId = 'm1'", ct);
        Assert.Equal("jellyfin://item/m1", key);
    }

    [Fact]
    public async Task Sync_IsIdempotent_RenamesUpdateInPlace()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await fixture.Syncer.SyncAsync(fixture.ProfileA, fixture.ConfigIdA, ct);
        var idBefore = await fixture.CountAsync("SELECT id FROM movies WHERE remoteId = 'm1'", ct);

        fixture.Handler.Movie1Name = "Alpha Movie (Director's Cut)";
        await fixture.Syncer.SyncAsync(fixture.ProfileA, fixture.ConfigIdA, ct);

        Assert.Equal(2, await fixture.CountAsync("SELECT COUNT(*) FROM movies", ct));
        Assert.Equal(idBefore, await fixture.CountAsync("SELECT id FROM movies WHERE remoteId = 'm1'", ct));
        Assert.Equal("Alpha Movie (Director's Cut)",
            await SingleStringAsync(fixture, "SELECT name FROM movies WHERE remoteId = 'm1'", ct));
    }

    [Fact]
    public async Task Sync_BrokenPagination_PreservesExistingCatalog()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await fixture.Syncer.SyncAsync(fixture.ProfileA, fixture.ConfigIdA, ct);
        Assert.Equal(2, await fixture.CountAsync("SELECT COUNT(*) FROM movies", ct));

        fixture.Handler.BrokenPagination = true;
        await Assert.ThrowsAsync<IOException>(
            () => fixture.Syncer.SyncAsync(fixture.ProfileA, fixture.ConfigIdA, ct));

        Assert.Equal(2, await fixture.CountAsync("SELECT COUNT(*) FROM movies", ct));
        Assert.Equal(2, await fixture.CountAsync("SELECT COUNT(*) FROM episodes", ct));
    }

    [Fact]
    public async Task Sync_CancellationDuringFetch_PromotesNothing()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.DelayItems = true;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Syncer.SyncAsync(fixture.ProfileA, fixture.ConfigIdA, cts.Token));

        Assert.Equal(0, await fixture.CountAsync("SELECT COUNT(*) FROM movies"));
        Assert.Equal(0, await fixture.CountAsync("SELECT COUNT(*) FROM series"));
    }

    [Fact]
    public async Task Pull_NewerServerWinsOlderAndEqualLose()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await fixture.Syncer.SyncAsync(fixture.ProfileA, fixture.ConfigIdA, ct);

        // Server at T2 pos 120s applied.
        var keyM1 = await MovieItemKeyAsync(fixture, "m1", ct);
        var afterFirst = await fixture.LibraryStore.GetProgressAsync(fixture.ProfileA, keyM1, ct);
        Assert.Equal(120_000, afterFirst!.PositionMs);

        // Local newer (T2+10s, pos 300s) must survive the next pull.
        await fixture.LibraryStore.SaveProgressAsync(
            new VodProgress(fixture.ProfileA, keyM1, 300_000, 600_000, T2 + 10_000), ct);
        await fixture.Syncer.SyncAsync(fixture.ProfileA, fixture.ConfigIdA, ct);
        Assert.Equal(300_000,
            (await fixture.LibraryStore.GetProgressAsync(fixture.ProfileA, keyM1, ct))!.PositionMs);

        // Equal timestamp (T2 exactly): seed pos 111s AT T2 — pull must not overwrite (not newer).
        await fixture.LibraryStore.SaveProgressAsync(
            new VodProgress(fixture.ProfileA, keyM1, 111_000, 600_000, T2), ct);
        await fixture.Syncer.SyncAsync(fixture.ProfileA, fixture.ConfigIdA, ct);
        // NOTE: SaveProgressAsync stamps its own row with the given UpdatedAt (T2) — pull requires
        // strictly greater, so 111s stays.
        Assert.Equal(111_000,
            (await fixture.LibraryStore.GetProgressAsync(fixture.ProfileA, keyM1, ct))!.PositionMs);
    }

    [Fact]
    public async Task Pull_TombstoneSuppressesResurrection_AndWatchedLandsInHistory()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await fixture.Syncer.SyncAsync(fixture.ProfileA, fixture.ConfigIdA, ct);

        var keyM1 = await MovieItemKeyAsync(fixture, "m1", ct);
        await using (var connection = await fixture.Temp.Database.OpenAsync(ct))
        {
            await TombstoneDao.RecordAsync(connection, fixture.ProfileA, "prog", keyM1, T2, ct);
        }

        await using (var connection = await fixture.Temp.Database.OpenAsync(ct))
        await using (var delete = connection.Command("DELETE FROM playback_progress WHERE profileId = $p")
                         .Bind("$p", fixture.ProfileA))
        {
            await delete.ExecuteNonQueryAsync(ct);
        }
        await fixture.Syncer.SyncAsync(fixture.ProfileA, fixture.ConfigIdA, ct);

        Assert.Null(await fixture.LibraryStore.GetProgressAsync(fixture.ProfileA, keyM1, ct));
        // Watched episode (ep-1 played) landed in history + series rollup.
        Assert.Equal(1, await fixture.CountAsync(
            $"SELECT COUNT(*) FROM watch_history WHERE profileId = {fixture.ProfileA} AND mediaType = 'EPISODE'", ct));
        Assert.Equal(1, await fixture.CountAsync(
            $"SELECT COUNT(*) FROM watch_history WHERE profileId = {fixture.ProfileA} AND mediaType = 'SERIES'", ct));
    }

    [Fact]
    public async Task Pull_IsolatedPerProfile_AndKidsExcluded()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;

        await fixture.Syncer.SyncAsync(fixture.ProfileA, fixture.ConfigIdA, ct);
        var keyM1 = await MovieItemKeyAsync(fixture, "m1", ct);
        Assert.NotNull(await fixture.LibraryStore.GetProgressAsync(fixture.ProfileA, keyM1, ct));
        Assert.Null(await fixture.LibraryStore.GetProgressAsync(fixture.ProfileB, keyM1, ct));

        var kidsConfig = await fixture.Configs.CreateJellyfinAsync(
            fixture.ProfileKids, "http://dav.test:8096", userId: "user-1", username: "alice",
            deviceId: "device-kids", accessToken: Token, ct);
        await fixture.Syncer.SyncAsync(fixture.ProfileKids, kidsConfig.Id, ct);
        Assert.Equal(0, await fixture.CountAsync(
            $"SELECT COUNT(*) FROM playback_progress WHERE profileId = {fixture.ProfileKids}", ct));
    }

    private static async Task<string> MovieItemKeyAsync(Fixture fixture, string remoteId, CancellationToken ct)
    {
        await using var connection = await fixture.Temp.Database.OpenAsync(ct);
        await using var command = connection.Command(
            "SELECT s.id FROM movies m JOIN sources s ON s.id = m.sourceId WHERE m.remoteId = $remote")
            .Bind("$remote", remoteId);
        var sourceId = Convert.ToInt64(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        return new VodKey(sourceId, remoteId).Value;
    }

    private static async Task<string> SingleStringAsync(Fixture fixture, string sql, CancellationToken ct)
    {
        await using var connection = await fixture.Temp.Database.OpenAsync(ct);
        await using var command = connection.Command(sql);
        return Convert.ToString(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
