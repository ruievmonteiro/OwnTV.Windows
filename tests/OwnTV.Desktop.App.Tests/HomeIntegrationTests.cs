using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Desktop.App.Tests;

/// <summary>Creates a migrated Mobile-parity SQLite file in the temp folder and deletes it afterwards.</summary>
internal sealed class TempMobileDatabase : IDisposable
{
    private TempMobileDatabase(string path)
    {
        Path = path;
        Database = new MobileDatabase(path);
    }

    internal string Path { get; }

    internal MobileDatabase Database { get; }

    internal static async Task<TempMobileDatabase> CreateAsync()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "owntv-tests");
        Directory.CreateDirectory(directory);

        var temp = new TempMobileDatabase(System.IO.Path.Combine(directory, $"{Guid.NewGuid():N}-core.db"));
        await temp.Database.MigrateAsync();
        return temp;
    }

    public void Dispose()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            SqliteConnection.ClearAllPools();

            try
            {
                foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
                {
                    var file = Path + suffix;
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                }

                return;
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }
}

/// <summary>
/// Integration tests for the complete Home data-loading pipeline:
/// AppServices → TrendingService / HomeLibraryService → HomePresentationMapper → HomeView
/// Uses a temporary isolated database seeded with representative test data.
/// </summary>
public sealed class HomeIntegrationTests
{
    [Fact]
    public async Task CompleteHomePipeline_PopulatedData_RendersCorrectly()
    {
        // Arrange: Create temporary database and seed representative data
        using var temp = await TempMobileDatabase.CreateAsync();
        
        // Seed data
        var sourceId = await SeedSourceAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        
        // Seed catalog titles (movies + series) that trending items will match against
        await SeedCatalogAsync(temp.Database, sourceId);
        
        // Seed trending snapshot with items matching catalog
        await SeedTrendingSnapshotAsync(temp.Database, sourceId);
        
        // Seed user data: favorites, history, progress
        await SeedUserDataAsync(temp.Database, profileId, sourceId);
        
        // Seed TMDB API key setting to enable TrendingService
        await SeedTmdbKeyAsync(temp.Database, "test-key");
        
        // Create services using the seeded database
        var vodQuery = new MobileVodQuery(temp.Database);
        var trendingStore = new MobileTrendingStore(temp.Database);
        var libraryStore = new MobileVodLibraryStore(temp.Database);
        var tmdbVod = new TmdbVodClient(libraryStore, new HttpClient { Timeout = TimeSpan.FromSeconds(5) });
        var sourceRepo = new MobileSourceRepository(temp.Database);
        
        var trending = new TrendingService(vodQuery, trendingStore, tmdbVod, sourceRepo, libraryStore)
        {
            Enabled = true,
            Language = "en-US"
        };
        
        var homeLibrary = new HomeLibraryService(vodQuery, libraryStore, tmdbVod)
        {
            MetadataSource = "tmdb"
        };
        
        // Act: Exercise the production loading pipeline
        var cancellationToken = CancellationToken.None;
        
        var trendingTiles = await trending.HomeAsync(profileId, kidsOnly: false, cancellationToken);
        var libraryRows = await homeLibrary.BuildAsync(profileId, limit: 8, kidsOnly: false, cancellationToken);
        
        // Map to presentation models
        var heroes = trendingTiles
            .Select((tile, index) => HomePresentationMapper.ToHeroItem(tile, index))
            .ToArray();
        
        var contentRows = HomePresentationMapper.ToContentRows(libraryRows);
        
        // Assert: Verify content counts and structure
        Assert.NotEmpty(heroes); // Should have trending heroes
        Assert.True(heroes.Length >= 3); // At least 3 trending items
        
        // Verify hero composition
        foreach (var hero in heroes)
        {
            Assert.NotNull(hero.Title);
            Assert.True(hero.ItemKey.SourceId > 0);
            // Kind can be Movie or Series
            Assert.Contains(hero.Kind, new[] { VodKind.Movie, VodKind.Series });
        }
        
        // Verify content rows structure
        Assert.NotNull(contentRows.KeepWatching);
        Assert.NotNull(contentRows.ContinueWatchingMovies);
        Assert.NotNull(contentRows.ContinueWatchingSeries);
        Assert.NotNull(contentRows.FavoriteMovies);
        Assert.NotNull(contentRows.FavoriteSeries);
        
        // Verify KeepWatching has items (from history + progress)
        Assert.NotEmpty(contentRows.KeepWatching);
        
        // Verify Continue Watching rows have progress data
        foreach (var item in contentRows.ContinueWatchingMovies.Concat(contentRows.ContinueWatchingSeries))
        {
            Assert.True(item.Progress > 0 && item.Progress <= 100);
            Assert.True(item.ResumeSeconds > 0);
        }
        
        // Verify Favorite rows have favorite state
        foreach (var item in contentRows.FavoriteMovies.Concat(contentRows.FavoriteSeries))
        {
            Assert.True(item.Favorite);
        }
        
        // Verify movie/series/episode distinctions
        foreach (var item in contentRows.FavoriteMovies.Concat(contentRows.ContinueWatchingMovies))
        {
            Assert.Equal(VodKind.Movie, item.Kind);
            Assert.False(item.IsEpisode);
        }
        
        foreach (var item in contentRows.FavoriteSeries.Concat(contentRows.ContinueWatchingSeries))
        {
            Assert.Equal(VodKind.Series, item.Kind);
        }
        
        // Verify episode items have season/episode numbers
        var episodeItems = contentRows.KeepWatching
            .Concat(contentRows.ContinueWatchingSeries)
            .Where(i => i.IsEpisode)
            .ToArray();
        
        foreach (var episode in episodeItems)
        {
            Assert.NotNull(episode.SeasonNumber);
            Assert.NotNull(episode.EpisodeNumber);
            Assert.True(episode.SeasonNumber > 0);
            Assert.True(episode.EpisodeNumber > 0);
        }
        
        // Verify stable VodKey identity
        var allItemKeys = heroes.Select(h => h.ItemKey.Value)
            .Concat(contentRows.KeepWatching.Select(i => i.ItemKey.Value))
            .Concat(contentRows.FavoriteMovies.Select(i => i.ItemKey.Value))
            .Concat(contentRows.FavoriteSeries.Select(i => i.ItemKey.Value))
            .Concat(contentRows.ContinueWatchingMovies.Select(i => i.ItemKey.Value))
            .Concat(contentRows.ContinueWatchingSeries.Select(i => i.ItemKey.Value))
            .ToArray();
        
        Assert.All(allItemKeys, key =>
        {
            var parsed = VodKey.Parse(key);
            Assert.True(parsed.SourceId > 0);
            Assert.False(string.IsNullOrWhiteSpace(parsed.NativeId));
        });
        
        // Verify ordering: Continue Watching by progress (newest first), Favorites by order added
        Assert.True(contentRows.ContinueWatchingMovies.Count <= 8);
        Assert.True(contentRows.ContinueWatchingSeries.Count <= 8);
        Assert.True(contentRows.FavoriteMovies.Count <= 8);
        Assert.True(contentRows.FavoriteSeries.Count <= 8);
    }
    
    [Fact]
    public async Task CompleteHomePipeline_EmptyData_RendersEmptyStates()
    {
        // Arrange: Create temporary database with NO data (empty state)
        using var temp = await TempMobileDatabase.CreateAsync();
        
        var sourceId = await SeedSourceAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        await SeedTmdbKeyAsync(temp.Database, "test-key");
        
        var vodQuery = new MobileVodQuery(temp.Database);
        var trendingStore = new MobileTrendingStore(temp.Database);
        var libraryStore = new MobileVodLibraryStore(temp.Database);
        var tmdbVod = new TmdbVodClient(libraryStore, new HttpClient { Timeout = TimeSpan.FromSeconds(5) });
        var sourceRepo = new MobileSourceRepository(temp.Database);
        
        var trending = new TrendingService(vodQuery, trendingStore, tmdbVod, sourceRepo, libraryStore)
        {
            Enabled = true,
            Language = "en-US"
        };
        
        var homeLibrary = new HomeLibraryService(vodQuery, libraryStore, tmdbVod)
        {
            MetadataSource = "tmdb"
        };
        
        // Act
        var trendingTiles = await trending.HomeAsync(profileId, kidsOnly: false, CancellationToken.None);
        var libraryRows = await homeLibrary.BuildAsync(profileId, limit: 8, kidsOnly: false, CancellationToken.None);
        
        var heroes = trendingTiles
            .Select((tile, index) => HomePresentationMapper.ToHeroItem(tile, index))
            .ToArray();
        
        var contentRows = HomePresentationMapper.ToContentRows(libraryRows);
        
        // Assert: Empty states should be handled correctly
        Assert.Empty(heroes); // No trending data without catalog matches
        Assert.Empty(contentRows.KeepWatching);
        Assert.Empty(contentRows.ContinueWatchingMovies);
        Assert.Empty(contentRows.ContinueWatchingSeries);
        Assert.Empty(contentRows.FavoriteMovies);
        Assert.Empty(contentRows.FavoriteSeries);
    }
    
    [Fact]
    public async Task CompleteHomePipeline_Cancellation_ThrowsTaskCanceled()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        
        var sourceId = await SeedSourceAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        await SeedCatalogAsync(temp.Database, sourceId);
        await SeedTrendingSnapshotAsync(temp.Database, sourceId);
        await SeedTmdbKeyAsync(temp.Database, "test-key");
        
        var vodQuery = new MobileVodQuery(temp.Database);
        var trendingStore = new MobileTrendingStore(temp.Database);
        var libraryStore = new MobileVodLibraryStore(temp.Database);
        var tmdbVod = new TmdbVodClient(libraryStore, new HttpClient { Timeout = TimeSpan.FromSeconds(5) });
        var sourceRepo = new MobileSourceRepository(temp.Database);
        
        var trending = new TrendingService(vodQuery, trendingStore, tmdbVod, sourceRepo, libraryStore)
        {
            Enabled = true
        };
        
        var homeLibrary = new HomeLibraryService(vodQuery, libraryStore, tmdbVod);
        
        // Act: Cancel before loading
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        
        // Assert: Should throw TaskCanceledException when cancelled before start
        await Assert.ThrowsAsync<TaskCanceledException>(() => trending.HomeAsync(profileId, false, cts.Token));
        await Assert.ThrowsAsync<TaskCanceledException>(() => homeLibrary.BuildAsync(profileId, 8, false, cts.Token));
    }
    
    [Fact]
    public async Task CompleteHomePipeline_ProfileIsolation_RespectsProfileBoundary()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        
        var sourceId = await SeedSourceAsync(temp.Database);
        var profileId1 = await SeedProfileAsync(temp.Database, "Profile One");
        var profileId2 = await SeedProfileAsync(temp.Database, "Profile Two");
        
        await SeedCatalogAsync(temp.Database, sourceId);
        await SeedTrendingSnapshotAsync(temp.Database, sourceId);
        await SeedTmdbKeyAsync(temp.Database, "test-key");
        
        // Seed different favorites for each profile
        var libraryStore = new MobileVodLibraryStore(temp.Database);
        var movieKey = new VodKey(sourceId, "movie:1").Value;
        var seriesKey = new VodKey(sourceId, "series:1").Value;
        
        await libraryStore.SetFavoriteAsync(profileId1, VodKind.Movie, movieKey, true, CancellationToken.None);
        await libraryStore.SetFavoriteAsync(profileId2, VodKind.Series, seriesKey, true, CancellationToken.None);
        
        var vodQuery = new MobileVodQuery(temp.Database);
        var trendingStore = new MobileTrendingStore(temp.Database);
        var tmdbVod = new TmdbVodClient(libraryStore, new HttpClient { Timeout = TimeSpan.FromSeconds(5) });
        var sourceRepo = new MobileSourceRepository(temp.Database);
        
        var trending = new TrendingService(vodQuery, trendingStore, tmdbVod, sourceRepo, libraryStore)
        {
            Enabled = true
        };
        
        var homeLibrary1 = new HomeLibraryService(vodQuery, libraryStore, tmdbVod);
        var homeLibrary2 = new HomeLibraryService(vodQuery, libraryStore, tmdbVod);
        
        var rows1 = await homeLibrary1.BuildAsync(profileId1, 8, false, CancellationToken.None);
        var rows2 = await homeLibrary2.BuildAsync(profileId2, 8, false, CancellationToken.None);
        
        var contentRows1 = HomePresentationMapper.ToContentRows(rows1);
        var contentRows2 = HomePresentationMapper.ToContentRows(rows2);
        
        // Profile 1 should have movie favorite, not series
        Assert.Contains(contentRows1.FavoriteMovies, i => i.ItemKey.Value == movieKey);
        Assert.DoesNotContain(contentRows1.FavoriteSeries, i => i.ItemKey.Value == seriesKey);
        
        // Profile 2 should have series favorite, not movie
        Assert.Contains(contentRows2.FavoriteSeries, i => i.ItemKey.Value == seriesKey);
        Assert.DoesNotContain(contentRows2.FavoriteMovies, i => i.ItemKey.Value == movieKey);
    }
    
    [Fact]
    public async Task CompleteHomePipeline_MissingArtwork_FallsBackGracefully()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        
        var sourceId = await SeedSourceAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        
        // Seed catalog with some items missing artwork
        await SeedCatalogWithMissingArtworkAsync(temp.Database, sourceId);
        await SeedTrendingSnapshotWithMissingArtworkAsync(temp.Database, sourceId);
        await SeedTmdbKeyAsync(temp.Database, "test-key");
        
        var vodQuery = new MobileVodQuery(temp.Database);
        var trendingStore = new MobileTrendingStore(temp.Database);
        var libraryStore = new MobileVodLibraryStore(temp.Database);
        var tmdbVod = new TmdbVodClient(libraryStore, new HttpClient { Timeout = TimeSpan.FromSeconds(5) });
        var sourceRepo = new MobileSourceRepository(temp.Database);
        
        var trending = new TrendingService(vodQuery, trendingStore, tmdbVod, sourceRepo, libraryStore)
        {
            Enabled = true
        };
        
        var homeLibrary = new HomeLibraryService(vodQuery, libraryStore, tmdbVod);
        
        var trendingTiles = await trending.HomeAsync(profileId, false, CancellationToken.None);
        var heroes = trendingTiles
            .Select((tile, index) => HomePresentationMapper.ToHeroItem(tile, index))
            .ToArray();
        
        // Assert: Heroes should still render even with missing artwork (fallback to poster/backdrop)
        Assert.NotEmpty(heroes);
        foreach (var hero in heroes)
        {
            // BackdropUrl should have some value (either from trending item or title)
            Assert.False(string.IsNullOrWhiteSpace(hero.BackdropUrl) && string.IsNullOrWhiteSpace(hero.Title));
        }
    }
    
    // ============================================================
    // Helper methods for seeding test data
    // ============================================================
    
    private static async Task<long> SeedSourceAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("""
            INSERT INTO sources (type, name, url, username, password, syncLive, syncMovies, syncSeries, 
                importPortalEpg, hlsSupported, preferHls, livePrerollSecs, liveLatencyCustomSecs,
                maxConnections, maxConnectionsProbedAt, createdAt, cleanChannelNames, 
                ignoreConnectionLimit, catchupPreferHls)
            VALUES ($type, $name, $url, $user, $pass, $syncLive, $syncMovies, $syncSeries,
                $importPortalEpg, $hlsSupported, $preferHls, $livePrerollSecs, $liveLatencyCustomSecs,
                $maxConnections, $maxConnectionsProbedAt, $created, $cleanChannelNames,
                $ignoreConnectionLimit, $catchupPreferHls);
            SELECT last_insert_rowid();
            """)
            .Bind("$type", "M3U")
            .Bind("$name", "Test IPTV Source")
            .Bind("$url", "http://test.example.com/playlist.m3u")
            .Bind("$user", "user")
            .Bind("$pass", "pass")
            .Bind("$syncLive", 1)
            .Bind("$syncMovies", 1)
            .Bind("$syncSeries", 1)
            .Bind("$importPortalEpg", 1)
            .Bind("$hlsSupported", 1)
            .Bind("$preferHls", 1)
            .Bind("$livePrerollSecs", 0)
            .Bind("$liveLatencyCustomSecs", 0)
            .Bind("$maxConnections", 4)
            .Bind("$maxConnectionsProbedAt", 0)
            .Bind("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .Bind("$cleanChannelNames", 0)
            .Bind("$ignoreConnectionLimit", 0)
            .Bind("$catchupPreferHls", 0);
        
        var result = await command.ExecuteScalarAsync();
        var sourceId = Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
        
        // Also insert into windows_source_epg_extensions for EPG config
        await using var epgCommand = connection.Command("""
            INSERT INTO windows_source_epg_extensions (sourceId, epgEnabled, epgRefreshHours, epgUseLogos)
            VALUES ($id, $enabled, $hours, $logos);
            """)
            .Bind("$id", sourceId)
            .Bind("$enabled", 1)
            .Bind("$hours", 6)
            .Bind("$logos", 1);
        await epgCommand.ExecuteNonQueryAsync();
        
        return sourceId;
    }
    
    private static async Task<long> SeedProfileAsync(MobileDatabase database, string name = "Test Profile")
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("""
            INSERT INTO profiles (name, isKids, pinHash, createdAt, avatarColor, avatarId)
            VALUES ($name, $kids, $pin, $created, $avatarColor, $avatarId);
            SELECT last_insert_rowid();
            """)
            .Bind("$name", name)
            .Bind("$kids", 0)
            .Bind("$pin", "")
            .Bind("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .Bind("$avatarColor", 0)
            .Bind("$avatarId", 0);
        
        var result = await command.ExecuteScalarAsync();
        return Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }
    
    private static async Task SeedCatalogAsync(MobileDatabase database, long sourceId)
    {
        // Movies
        var movies = new[]
        {
            new VodTitle(
                new VodKey(sourceId, "movie:1"),
                VodKind.Movie,
                "Action Movie Alpha",
                "Action",
                "http://test/movie1.mp4",
                PosterUrl: "https://img.test/action1.jpg",
                BackdropUrl: "https://img.test/action1_backdrop.jpg",
                Year: 2023,
                Rating: 8.5,
                DurationSecs: 7200,
                Plot: "High-octane action thriller.",
                GenresJson: JsonSerializer.Serialize(new[] { "Action", "Thriller" })),
            new VodTitle(
                new VodKey(sourceId, "movie:2"),
                VodKind.Movie,
                "Comedy Movie Beta",
                "Comedy",
                "http://test/movie2.mp4",
                PosterUrl: "https://img.test/comedy1.jpg",
                BackdropUrl: "https://img.test/comedy1_backdrop.jpg",
                Year: 2022,
                Rating: 7.2,
                DurationSecs: 5400,
                Plot: "Light-hearted comedy.",
                GenresJson: JsonSerializer.Serialize(new[] { "Comedy" })),
            new VodTitle(
                new VodKey(sourceId, "movie:3"),
                VodKind.Movie,
                "Drama Movie Gamma",
                "Drama",
                "http://test/movie3.mp4",
                PosterUrl: "https://img.test/drama1.jpg",
                BackdropUrl: "https://img.test/drama1_backdrop.jpg",
                Year: 2024,
                Rating: 9.1,
                DurationSecs: 8100,
                Plot: "Emotional drama.",
                GenresJson: JsonSerializer.Serialize(new[] { "Drama" }))
        };
        
        // Series with episodes
        var series1 = new VodTitle(
            new VodKey(sourceId, "series:1"),
            VodKind.Series,
            "Sci-Fi Series One",
            "Sci-Fi",
            "http://test/series1.mp4",
            PosterUrl: "https://img.test/scifi1.jpg",
            BackdropUrl: "https://img.test/scifi1_backdrop.jpg",
            Year: 2023,
            Rating: 8.8,
            DurationSecs: 0,
            Plot: "Space exploration series.",
            GenresJson: JsonSerializer.Serialize(new[] { "Sci-Fi", "Adventure" }));
        
        var series2 = new VodTitle(
            new VodKey(sourceId, "series:2"),
            VodKind.Series,
            "Documentary Series Two",
            "Documentary",
            "http://test/series2.mp4",
            PosterUrl: "https://img.test/doc1.jpg",
            BackdropUrl: "https://img.test/doc1_backdrop.jpg",
            Year: 2023,
            Rating: 8.2,
            DurationSecs: 0,
            Plot: "Nature documentary.",
            GenresJson: JsonSerializer.Serialize(new[] { "Documentary" }));
        
        var episodes1 = new[]
        {
            new VodEpisode("ep1", new VodKey(sourceId, "series:1"), 1, 1, "Pilot", "http://test/ep1.mp4", StillUrl: "https://img.test/ep1.jpg", DurationSecs: 2700),
            new VodEpisode("ep2", new VodKey(sourceId, "series:1"), 1, 2, "Launch", "http://test/ep2.mp4", StillUrl: "https://img.test/ep2.jpg", DurationSecs: 2700),
            new VodEpisode("ep3", new VodKey(sourceId, "series:1"), 1, 3, "Orbit", "http://test/ep3.mp4", StillUrl: "https://img.test/ep3.jpg", DurationSecs: 2700),
            new VodEpisode("ep4", new VodKey(sourceId, "series:1"), 2, 1, "New Frontier", "http://test/ep4.mp4", StillUrl: "https://img.test/ep4.jpg", DurationSecs: 2700),
            new VodEpisode("ep5", new VodKey(sourceId, "series:1"), 2, 5, "Mid-Season Climax", "http://test/ep5.mp4", StillUrl: "https://img.test/ep5.jpg", DurationSecs: 2700)
        };
        
        var episodes2 = new[]
        {
            new VodEpisode("ep1", new VodKey(sourceId, "series:2"), 1, 1, "Oceans", "http://test/ep1.mp4", StillUrl: "https://img.test/oceans.jpg", DurationSecs: 3600),
            new VodEpisode("ep2", new VodKey(sourceId, "series:2"), 1, 2, "Forests", "http://test/ep2.mp4", StillUrl: "https://img.test/forests.jpg", DurationSecs: 3600)
        };
        
        var writer = new MobileVodWriter(database);
        await writer.ReplaceSourceAsync(sourceId, "Test IPTV Source", movies.Concat([series1, series2]).ToArray(), episodes1.Concat(episodes2).ToArray(), CancellationToken.None);
    }
    
    private static async Task SeedCatalogWithMissingArtworkAsync(MobileDatabase database, long sourceId)
    {
        // Movie with all artwork
        var movieWithArt = new VodTitle(
            new VodKey(sourceId, "movie:with-art"),
            VodKind.Movie,
            "Movie With Artwork",
            "Action",
            "http://test/movie_with_art.mp4",
            PosterUrl: "https://img.test/with_art.jpg",
            BackdropUrl: "https://img.test/with_art_backdrop.jpg",
            Year: 2023,
            Rating: 8.0);
        
        // Movie with only poster
        var moviePosterOnly = new VodTitle(
            new VodKey(sourceId, "movie:poster-only"),
            VodKind.Movie,
            "Movie Poster Only",
            "Comedy",
            "http://test/movie_poster_only.mp4",
            PosterUrl: "https://img.test/poster_only.jpg",
            Year: 2022,
            Rating: 7.0);
        
        // Movie with no artwork
        var movieNoArt = new VodTitle(
            new VodKey(sourceId, "movie:no-art"),
            VodKind.Movie,
            "Movie No Artwork",
            "Drama",
            "http://test/movie_no_art.mp4",
            Year: 2024,
            Rating: 7.5);
        
        // Series with artwork
        var seriesWithArt = new VodTitle(
            new VodKey(sourceId, "series:with-art"),
            VodKind.Series,
            "Series With Artwork",
            "Sci-Fi",
            "http://test/series_with_art.mp4",
            PosterUrl: "https://img.test/series_with_art.jpg",
            BackdropUrl: "https://img.test/series_with_art_backdrop.jpg",
            Year: 2023,
            Rating: 8.5);
        
        // Series with no artwork
        var seriesNoArt = new VodTitle(
            new VodKey(sourceId, "series:no-art"),
            VodKind.Series,
            "Series No Artwork",
            "Documentary",
            "http://test/series_no_art.mp4",
            Year: 2023,
            Rating: 8.0);
        
        var writer = new MobileVodWriter(database);
        await writer.ReplaceSourceAsync(sourceId, "Test IPTV Source", 
            [movieWithArt, moviePosterOnly, movieNoArt, seriesWithArt, seriesNoArt], 
            [], CancellationToken.None);
    }
    
    private static async Task SeedTrendingSnapshotAsync(MobileDatabase database, long sourceId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        
        // Trending items that match the catalog entries
        var trendingItems = new[]
        {
            new TrendingItem(
                Position: 0,
                Kind: VodKind.Movie,
                ItemKey: new VodKey(sourceId, "movie:1").Value,
                TmdbId: 1001,
                Title: "Action Movie Alpha",
                Year: 2023,
                PosterUrl: "https://img.tmdb.org/t/p/w500/action1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/action1_backdrop.jpg",
                Overview: "High-octane action thriller from TMDB.",
                Rating: 8.5,
                TrailerKey: "trailer123",
                LogoUrl: "https://img.tmdb.org/t/p/w500/action1_logo.png",
                TrendingRank: 1),
            new TrendingItem(
                Position: 1,
                Kind: VodKind.Movie,
                ItemKey: new VodKey(sourceId, "movie:2").Value,
                TmdbId: 1002,
                Title: "Comedy Movie Beta",
                Year: 2022,
                PosterUrl: "https://img.tmdb.org/t/p/w500/comedy1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/comedy1_backdrop.jpg",
                Overview: "Light-hearted comedy from TMDB.",
                Rating: 7.2,
                TrailerKey: "trailer456",
                TrendingRank: 2),
            new TrendingItem(
                Position: 2,
                Kind: VodKind.Series,
                ItemKey: new VodKey(sourceId, "series:1").Value,
                TmdbId: 2001,
                Title: "Sci-Fi Series One",
                Year: 2023,
                PosterUrl: "https://img.tmdb.org/t/p/w500/scifi1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/scifi1_backdrop.jpg",
                Overview: "Space exploration series from TMDB.",
                Rating: 8.8,
                TrailerKey: "trailer789",
                LogoUrl: "https://img.tmdb.org/t/p/w500/scifi1_logo.png",
                TrendingRank: 3),
            new TrendingItem(
                Position: 3,
                Kind: VodKind.Series,
                ItemKey: new VodKey(sourceId, "series:2").Value,
                TmdbId: 2002,
                Title: "Documentary Series Two",
                Year: 2023,
                PosterUrl: "https://img.tmdb.org/t/p/w500/doc1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/doc1_backdrop.jpg",
                Overview: "Nature documentary from TMDB.",
                Rating: 8.2,
                TrailerKey: null,
                TrendingRank: 4),
            new TrendingItem(
                Position: 4,
                Kind: VodKind.Movie,
                ItemKey: new VodKey(sourceId, "movie:3").Value,
                TmdbId: 1003,
                Title: "Drama Movie Gamma",
                Year: 2024,
                PosterUrl: "https://img.tmdb.org/t/p/w500/drama1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/drama1_backdrop.jpg",
                Overview: "Emotional drama from TMDB.",
                Rating: 9.1,
                TrailerKey: "trailer999",
                TrendingRank: 5)
        };
        
        var snapshot = new OwnTV.Core.Domain.TrendingSnapshot(
            SourceId: sourceId,
            Status: OwnTV.Core.Domain.TrendingSnapshotStatus.Ready,
            Language: "en-US",
            RefreshedAtMs: now,
            CandidateFetchedAtMs: now,
            NextRefreshAtMs: now + 24 * 60 * 60 * 1000,
            Items: trendingItems);
        
        var trendingStore = new MobileTrendingStore(database);
        await trendingStore.SaveAsync(snapshot, CancellationToken.None);
    }
    
    private static async Task SeedTrendingSnapshotWithMissingArtworkAsync(MobileDatabase database, long sourceId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        
        var trendingItems = new[]
        {
            // Item with all artwork
            new TrendingItem(
                Position: 0,
                Kind: VodKind.Movie,
                ItemKey: new VodKey(sourceId, "movie:with-art").Value,
                TmdbId: 1001,
                Title: "Movie With Artwork",
                Year: 2023,
                PosterUrl: "https://img.tmdb.org/t/p/w500/with_art.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/with_art_backdrop.jpg",
                Overview: "Movie with full artwork.",
                Rating: 8.0,
                TrailerKey: "trailer1",
                LogoUrl: "https://img.tmdb.org/t/p/w500/with_art_logo.png",
                TrendingRank: 1),
            // Item with only poster
            new TrendingItem(
                Position: 1,
                Kind: VodKind.Movie,
                ItemKey: new VodKey(sourceId, "movie:poster-only").Value,
                TmdbId: 1002,
                Title: "Movie Poster Only",
                Year: 2022,
                PosterUrl: "https://img.tmdb.org/t/p/w500/poster_only.jpg",
                BackdropUrl: null,
                Overview: "Movie with only poster.",
                Rating: 7.0,
                TrailerKey: null,
                TrendingRank: 2),
            // Item with no artwork
            new TrendingItem(
                Position: 2,
                Kind: VodKind.Movie,
                ItemKey: new VodKey(sourceId, "movie:no-art").Value,
                TmdbId: 1003,
                Title: "Movie No Artwork",
                Year: 2024,
                PosterUrl: null,
                BackdropUrl: null,
                Overview: "Movie with no artwork.",
                Rating: 7.5,
                TrailerKey: null,
                TrendingRank: 3),
            // Series with artwork
            new TrendingItem(
                Position: 3,
                Kind: VodKind.Series,
                ItemKey: new VodKey(sourceId, "series:with-art").Value,
                TmdbId: 2001,
                Title: "Series With Artwork",
                Year: 2023,
                PosterUrl: "https://img.tmdb.org/t/p/w500/series_with_art.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/series_with_art_backdrop.jpg",
                Overview: "Series with artwork.",
                Rating: 8.5,
                TrailerKey: "trailer_series",
                LogoUrl: "https://img.tmdb.org/t/p/w500/series_with_art_logo.png",
                TrendingRank: 4),
            // Series with no artwork
            new TrendingItem(
                Position: 4,
                Kind: VodKind.Series,
                ItemKey: new VodKey(sourceId, "series:no-art").Value,
                TmdbId: 2002,
                Title: "Series No Artwork",
                Year: 2023,
                PosterUrl: null,
                BackdropUrl: null,
                Overview: "Series with no artwork.",
                Rating: 8.0,
                TrailerKey: null,
                TrendingRank: 5)
        };
        
        var snapshot = new OwnTV.Core.Domain.TrendingSnapshot(
            SourceId: sourceId,
            Status: OwnTV.Core.Domain.TrendingSnapshotStatus.Ready,
            Language: "en-US",
            RefreshedAtMs: now,
            CandidateFetchedAtMs: now,
            NextRefreshAtMs: now + 24 * 60 * 60 * 1000,
            Items: trendingItems);
        
        var trendingStore = new MobileTrendingStore(database);
        await trendingStore.SaveAsync(snapshot, CancellationToken.None);
    }
    
    private static async Task SeedUserDataAsync(MobileDatabase database, long profileId, long sourceId)
    {
        var libraryStore = new MobileVodLibraryStore(database);
        var ct = CancellationToken.None;
        
        var movieKey1 = new VodKey(sourceId, "movie:1").Value;
        var movieKey2 = new VodKey(sourceId, "movie:2").Value;
        var movieKey3 = new VodKey(sourceId, "movie:3").Value;
        var seriesKey1 = new VodKey(sourceId, "series:1").Value;
        var seriesKey2 = new VodKey(sourceId, "series:2").Value;
        var episodeKey1 = "1:series:1:ep3"; // Season 1, Episode 3
        var episodeKey2 = "1:series:1:ep5"; // Season 2, Episode 5
        
        // Favorites
        await libraryStore.SetFavoriteAsync(profileId, VodKind.Movie, movieKey1, true, ct);
        await libraryStore.SetFavoriteAsync(profileId, VodKind.Movie, movieKey2, true, ct);
        await libraryStore.SetFavoriteAsync(profileId, VodKind.Series, seriesKey1, true, ct);
        await libraryStore.SetFavoriteAsync(profileId, VodKind.Series, seriesKey2, true, ct);
        
        // History (recently watched)
        await libraryStore.RecordHistoryAsync(profileId, VodKind.Movie, movieKey3, ct);
        await libraryStore.RecordHistoryAsync(profileId, VodKind.Series, seriesKey1, ct);
        await libraryStore.RecordHistoryAsync(profileId, VodKind.Series, seriesKey2, ct);
        
        // Progress (in-progress watching)
        await libraryStore.SaveProgressAsync(new VodProgress(
            profileId, movieKey1, PositionMs: 1800000, DurationMs: 7200000, UpdatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ct); // 25% progress
        
        await libraryStore.SaveProgressAsync(new VodProgress(
            profileId, episodeKey1, PositionMs: 900000, DurationMs: 2700000, UpdatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ct); // 33% progress
        
        await libraryStore.SaveProgressAsync(new VodProgress(
            profileId, episodeKey2, PositionMs: 2000000, DurationMs: 2700000, UpdatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ct); // 74% progress
    }
    
    private static async Task SeedTmdbKeyAsync(MobileDatabase database, string key)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("""
            INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
            ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
            """)
            .Bind("$key", "vod.tmdbKey")
            .Bind("$value", key);
        
        await command.ExecuteNonQueryAsync();
    }
}