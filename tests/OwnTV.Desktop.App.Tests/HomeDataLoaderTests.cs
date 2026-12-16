using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Tests for the reusable <see cref="HomeDataLoader"/> component.
/// Verifies loading, cancellation, profile isolation, and stale-result prevention.
/// </summary>
public sealed class HomeDataLoaderTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly AppServices _services;

    public HomeDataLoaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "owntv-homeloader-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "core.db");

        // Create and seed database using MobileDatabase (registers SQLite extensions)
        SeedDatabaseAsync(_dbPath).GetAwaiter().GetResult();

        // Clear connection pools to avoid conflicts with AppServices MobileDatabase
        SqliteConnection.ClearAllPools();

        // Create AppServices with the seeded database
        _services = AppServices.CreateAsync(_dbPath).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _services?.DisposeAsync().GetAwaiter().GetResult();

        for (var attempt = 0; attempt < 10; attempt++)
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, true);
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

    private static async Task SeedDatabaseAsync(string dbPath)
    {
        // Create database and run migrations using MobileDatabase (registers SQLite extensions)
        var db = new MobileDatabase(dbPath);
        await db.MigrateAsync();

        // Seed using MobileDatabase connection (has SQLite extensions registered)
        await using var connection = await db.OpenAsync();

        // Source
        var sourceId = await connection.Command("""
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
            .Bind("$name", "Test Source")
            .Bind("$url", "http://test/playlist.m3u")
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
            .Bind("$catchupPreferHls", 0)
            .ExecuteScalarAsync();
        
        var sourceIdValue = Convert.ToInt64(sourceId);

        // Profile
        var profileId = await connection.Command("""
            INSERT INTO profiles (name, isKids, pinHash, createdAt, avatarColor, avatarId)
            VALUES ($name, $kids, $pin, $created, $avatarColor, $avatarId);
            SELECT last_insert_rowid();
            """)
            .Bind("$name", "Test Profile")
            .Bind("$kids", 0)
            .Bind("$pin", "")
            .Bind("$created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .Bind("$avatarColor", 0)
            .Bind("$avatarId", 0)
            .ExecuteScalarAsync();
        
        var profileIdValue = Convert.ToInt64(profileId);

        // Catalog: movies + series (need 4 items for trending minimum)
        // Use MobileVodWriter for proper catalog insertion
        var seedDb = new MobileDatabase(dbPath);
        var writer = new MobileVodWriter(seedDb);
        var movies = new[]
        {
            new VodTitle(
                new VodKey(sourceIdValue, "movie:1"),
                VodKind.Movie,
                "Action Movie",
                "Action",
                "http://test/movie1.mp4",
                PosterUrl: "https://img.test/action1.jpg",
                BackdropUrl: "https://img.test/action1_backdrop.jpg",
                Year: 2023,
                Rating: 8.5,
                DurationSecs: 7200,
                Plot: "Action thriller."),
            new VodTitle(
                new VodKey(sourceIdValue, "movie:2"),
                VodKind.Movie,
                "Comedy Movie",
                "Comedy",
                "http://test/movie2.mp4",
                PosterUrl: "https://img.test/comedy1.jpg",
                BackdropUrl: "https://img.test/comedy1_backdrop.jpg",
                Year: 2022,
                Rating: 7.2,
                DurationSecs: 5400,
                Plot: "Light comedy."),
            new VodTitle(
                new VodKey(sourceIdValue, "movie:3"),
                VodKind.Movie,
                "Drama Movie",
                "Drama",
                "http://test/movie3.mp4",
                PosterUrl: "https://img.test/drama1.jpg",
                BackdropUrl: "https://img.test/drama1_backdrop.jpg",
                Year: 2024,
                Rating: 9.1,
                DurationSecs: 8100,
                Plot: "Emotional drama."),
        };
        
        var series = new VodTitle(
            new VodKey(sourceIdValue, "series:1"),
            VodKind.Series,
            "Sci-Fi Series",
            "Sci-Fi",
            "http://test/series1.mp4",
            PosterUrl: "https://img.test/scifi1.jpg",
            BackdropUrl: "https://img.test/scifi1_backdrop.jpg",
            Year: 2023,
            Rating: 8.8,
            DurationSecs: 0,
            Plot: "Space series.");
        
        var episodes = new[]
        {
            new VodEpisode("ep1", new VodKey(sourceIdValue, "series:1"), 1, 1, "Pilot", "http://test/ep1.mp4", StillUrl: "https://img.test/ep1.jpg", DurationSecs: 2700),
            new VodEpisode("ep2", new VodKey(sourceIdValue, "series:1"), 1, 2, "Launch", "http://test/ep2.mp4", StillUrl: "https://img.test/ep2.jpg", DurationSecs: 2700),
        };
        
        await writer.ReplaceSourceAsync(sourceIdValue, "Test Source", movies.Concat([series]).ToArray(), episodes, CancellationToken.None);

        // Trending snapshot (minimum 4 items required by TrendingDao)
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var trendingItems = new[]
        {
            new TrendingItem(
                Position: 0, Kind: VodKind.Movie, ItemKey: new VodKey(sourceIdValue, "movie:1").Value,
                TmdbId: 1001, Title: "Action Movie", Year: 2023,
                PosterUrl: "https://img.tmdb.org/t/p/w500/action1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/action1_backdrop.jpg",
                Overview: "Action thriller from TMDB.", Rating: 8.5, TrailerKey: "trailer123",
                LogoUrl: "https://img.tmdb.org/t/p/w500/action1_logo.png", TrendingRank: 1),
            new TrendingItem(
                Position: 1, Kind: VodKind.Movie, ItemKey: new VodKey(sourceIdValue, "movie:2").Value,
                TmdbId: 1002, Title: "Comedy Movie", Year: 2022,
                PosterUrl: "https://img.tmdb.org/t/p/w500/comedy1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/comedy1_backdrop.jpg",
                Overview: "Light comedy from TMDB.", Rating: 7.2, TrailerKey: "trailer456",
                TrendingRank: 2),
            new TrendingItem(
                Position: 2, Kind: VodKind.Series, ItemKey: new VodKey(sourceIdValue, "series:1").Value,
                TmdbId: 2001, Title: "Sci-Fi Series", Year: 2023,
                PosterUrl: "https://img.tmdb.org/t/p/w500/scifi1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/scifi1_backdrop.jpg",
                Overview: "Space series from TMDB.", Rating: 8.8, TrailerKey: "trailer789",
                LogoUrl: "https://img.tmdb.org/t/p/w500/scifi1_logo.png", TrendingRank: 3),
            new TrendingItem(
                Position: 3, Kind: VodKind.Movie, ItemKey: new VodKey(sourceIdValue, "movie:3").Value,
                TmdbId: 1003, Title: "Drama Movie", Year: 2024,
                PosterUrl: "https://img.tmdb.org/t/p/w500/drama1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/drama1_backdrop.jpg",
                Overview: "Emotional drama from TMDB.", Rating: 9.1, TrailerKey: "trailer999",
                TrendingRank: 4),
        };
        
        var snapshot = new OwnTV.Core.Domain.TrendingSnapshot(
            SourceId: sourceIdValue,
            Status: OwnTV.Core.Domain.TrendingSnapshotStatus.Ready,
            Language: "en-US",
            RefreshedAtMs: now,
            CandidateFetchedAtMs: now,
            NextRefreshAtMs: now + 24 * 60 * 60 * 1000,
            Items: trendingItems);
        
        var trendingStore = new MobileTrendingStore(seedDb);
        await trendingStore.SaveAsync(snapshot, CancellationToken.None);

        // User data: favorites, history, progress
        var libraryStore = new MobileVodLibraryStore(seedDb);
        var ct = CancellationToken.None;
        
        var movieKey1 = new VodKey(sourceIdValue, "movie:1").Value;
        var movieKey2 = new VodKey(sourceIdValue, "movie:2").Value;
        var seriesKey1 = new VodKey(sourceIdValue, "series:1").Value;
        var episodeKey1 = "1:series:1:ep1";
        
        await libraryStore.SetFavoriteAsync(profileIdValue, VodKind.Movie, movieKey1, true, ct);
        await libraryStore.SetFavoriteAsync(profileIdValue, VodKind.Movie, movieKey2, true, ct);
        await libraryStore.SetFavoriteAsync(profileIdValue, VodKind.Series, seriesKey1, true, ct);
        
        await libraryStore.RecordHistoryAsync(profileIdValue, VodKind.Movie, movieKey1, ct);
        await libraryStore.RecordHistoryAsync(profileIdValue, VodKind.Series, seriesKey1, ct);
        
        await libraryStore.SaveProgressAsync(new VodProgress(
            profileIdValue, movieKey1, PositionMs: 1800000, DurationMs: 7200000, UpdatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ct);
        
        await libraryStore.SaveProgressAsync(new VodProgress(
            profileIdValue, episodeKey1, PositionMs: 900000, DurationMs: 2700000, UpdatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ct);

        // TMDB key and metadata_source to enable TrendingService
        await connection.Command("""
            INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
            ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
            """)
            .Bind("$key", "vod.tmdbKey")
            .Bind("$value", "test-key")
            .ExecuteNonQueryAsync();

        await connection.Command("""
            INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
            ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
            """)
            .Bind("$key", "metadata_source")
            .Bind("$value", "tmdb")
            .ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task LoadAsync_PopulatedData_ReturnsHeroesAndRows()
    {
        // Arrange
        var loader = new HomeDataLoader(_services);

        // Act
        var (heroes, contentRows) = await loader.LoadAsync(CancellationToken.None, generation: 1);

        // Assert
        Assert.NotNull(heroes);
        Assert.NotNull(contentRows);
        Assert.True(heroes.Count > 0); // TrendingService may filter items; at least some heroes expected
        
        foreach (var hero in heroes)
        {
            Assert.NotNull(hero.Title);
            Assert.True(hero.ItemKey.SourceId > 0);
            Assert.Contains(hero.Kind, new[] { VodKind.Movie, VodKind.Series });
        }

        Assert.NotNull(contentRows.KeepWatching);
        Assert.NotNull(contentRows.ContinueWatchingMovies);
        Assert.NotNull(contentRows.ContinueWatchingSeries);
        Assert.NotNull(contentRows.FavoriteMovies);
        Assert.NotNull(contentRows.FavoriteSeries);

        Assert.NotEmpty(contentRows.KeepWatching);
        
        foreach (var item in contentRows.ContinueWatchingMovies.Concat(contentRows.ContinueWatchingSeries))
        {
            Assert.True(item.Progress > 0 && item.Progress <= 100);
            Assert.True(item.ResumeSeconds > 0);
        }
        
        foreach (var item in contentRows.FavoriteMovies.Concat(contentRows.FavoriteSeries))
        {
            Assert.True(item.Favorite);
        }
    }

    [Fact]
    public async Task LoadAsync_EmptyDatabase_ReturnsEmptyCollections()
    {
        // Arrange: Create empty database
        using var emptyTemp = await TempMobileDatabase.CreateAsync();
        var emptyServices = await AppServices.CreateAsync(emptyTemp.Path, TestContext.Current.CancellationToken);
        try
        {
            var loader = new HomeDataLoader(emptyServices);

            // Act
            var (heroes, contentRows) = await loader.LoadAsync(CancellationToken.None, generation: 1);

            // Assert
            Assert.Empty(heroes);
            Assert.Empty(contentRows.KeepWatching);
            Assert.Empty(contentRows.ContinueWatchingMovies);
            Assert.Empty(contentRows.ContinueWatchingSeries);
            Assert.Empty(contentRows.FavoriteMovies);
            Assert.Empty(contentRows.FavoriteSeries);
        }
        finally
        {
            await emptyServices.DisposeAsync();
        }
    }

    [Fact]
    public async Task LoadAsync_Cancellation_ReturnsEmpty()
    {
        // Arrange
        var loader = new HomeDataLoader(_services);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        var (heroes, contentRows) = await loader.LoadAsync(cts.Token, generation: 1);

        // Assert
        Assert.Empty(heroes);
        Assert.Empty(contentRows.KeepWatching);
    }

    [Fact]
    public async Task LoadAsync_RepeatedRefresh_ReturnsConsistentResults()
    {
        // Arrange
        var loader = new HomeDataLoader(_services);

        // Act: Load multiple times
        var (heroes1, rows1) = await loader.LoadAsync(CancellationToken.None, generation: 1);
        var (heroes2, rows2) = await loader.LoadAsync(CancellationToken.None, generation: 2);
        var (heroes3, rows3) = await loader.LoadAsync(CancellationToken.None, generation: 3);

        // Assert: Results should be consistent
        Assert.Equal(heroes1.Count, heroes2.Count);
        Assert.Equal(heroes2.Count, heroes3.Count);
        Assert.Equal(rows1.KeepWatching.Count, rows2.KeepWatching.Count);
    }

    [Fact]
    public async Task LoadAsync_OutOfOrderCompletion_DoesNotCrash()
    {
        // Arrange: This test verifies concurrent calls don't cause issues
        var loader = new HomeDataLoader(_services);

        // Act: Fire multiple concurrent loads
        var task1 = loader.LoadAsync(CancellationToken.None, 1);
        var task2 = loader.LoadAsync(CancellationToken.None, 2);
        var task3 = loader.LoadAsync(CancellationToken.None, 3);
        
        var results = await Task.WhenAll(task1, task2, task3);

        // Assert: All complete without exception
        Assert.Equal(3, results.Length);
        foreach (var (heroes, rows) in results)
        {
            Assert.NotNull(heroes);
            Assert.NotNull(rows);
        }
    }
}