using System;
using System.Collections.Generic;
using System.Linq;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Presentation;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Unit tests for the Home data presentation pipeline.
/// Tests the mapping from production models to presentation models.
/// </summary>
public sealed class HomePresentationPipelineTests
{
    [Fact]
    public void ToHeroItem_MapsAllFieldsCorrectly()
    {
        var tile = new HomeVodTile(
            new VodTitle(
                new VodKey(1, "trending:movie:1"),
                VodKind.Movie,
                "Trending Movie Alpha",
                "Action",
                "https://host/alpha.mp4",
                PosterUrl: "https://img.tmdb.org/t/p/w500/poster1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/backdrop1.jpg",
                Year: 2024,
                Rating: 8.5,
                DurationSecs: 7200,
                Plot: "An action-packed thriller."),
            Episode: null,
            ItemKey: "1:trending:movie:1",
            Subtitle: "Action",
            Progress: 0,
            ImageUrl: "https://img.tmdb.org/t/p/w500/poster1.jpg",
            TrailerKey: "trailer123",
            Favorite: true,
            ResumeSeconds: 0,
            Overview: "An action-packed thriller.",
            BackdropUrl: "https://img.tmdb.org/t/p/w1280/backdrop1.jpg",
            LogoUrl: "https://img.tmdb.org/t/p/w500/logo1.jpg",
            TrendingRank: 1,
            WatchedAtMs: 0);
        
        var hero = HomePresentationMapper.ToHeroItem(tile, 0);
        
        Assert.Equal("Trending Movie Alpha", hero.Title);
        Assert.Equal("Action", hero.Metadata);
        Assert.Contains("action-packed thriller", hero.Synopsis);
        Assert.Equal("★ 8.5", hero.RatingText);
        Assert.True(hero.HasTrailer);
        Assert.Equal(VodKind.Movie, hero.Kind);
        Assert.Equal(new VodKey(1, "trending:movie:1"), hero.ItemKey);
        Assert.NotNull(hero.BackdropUrl);
        Assert.StartsWith("https://", hero.BackdropUrl!);
        Assert.Equal("https://www.youtube.com/watch?v=trailer123", hero.TrailerUrl);
        Assert.True(hero.Favorite);
        Assert.Equal(1, hero.TrendingRank);
        Assert.Equal("#1 in Trending · Movies", hero.Eyebrow);
    }
    
    [Fact]
    public void ToHeroItem_SeriesWithTrendingRank_UsesRankInEyebrow()
    {
        var tile = new HomeVodTile(
            new VodTitle(
                new VodKey(1, "trending:series:1"),
                VodKind.Series,
                "Trending Series Alpha",
                "Thriller",
                string.Empty,
                PosterUrl: "https://img.tmdb.org/t/p/w500/series1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/series_backdrop1.jpg",
                Year: 2023,
                Rating: 8.7,
                DurationSecs: 0,
                Plot: "A thrilling series.",
                GenresJson: "[\"Thriller\",\"Mystery\"]"),
            Episode: null,
            ItemKey: "1:trending:series:1",
            Subtitle: "Thriller",
            Progress: 0,
            ImageUrl: "https://img.tmdb.org/t/p/w500/series1.jpg",
            TrailerKey: "trailer456",
            Favorite: false,
            ResumeSeconds: 0,
            Overview: "A thrilling series.",
            BackdropUrl: "https://img.tmdb.org/t/p/w1280/series_backdrop1.jpg",
            LogoUrl: "https://img.tmdb.org/t/p/w500/logo_series1.jpg",
            TrendingRank: 27,
            WatchedAtMs: 0);
        
        var hero = HomePresentationMapper.ToHeroItem(tile, 0);
        
        Assert.Equal("Trending Series Alpha", hero.Title);
        Assert.Equal(VodKind.Series, hero.Kind);
        Assert.Equal(27, hero.TrendingRank);
        Assert.Equal("#27 in Trending · Series", hero.Eyebrow);
        Assert.Equal(VodKind.Series, hero.Kind);
    }
    
    [Fact]
    public void Mapper_HandlesMissingArtworkAndMetadata_Gracefully()
    {
        var tileNoArt = new HomeVodTile(
            new VodTitle(
                new VodKey(1, "missing:art:1"),
                VodKind.Movie,
                "No Artwork Movie",
                "Western",
                "https://host/noart.mp4",
                PosterUrl: null,
                BackdropUrl: null,
                Year: 2021,
                Rating: 6.5,
                DurationSecs: 5400,
                Plot: null),
            Episode: null,
            ItemKey: "1:missing:art:1",
            Subtitle: "Western",
            Progress: 0,
            ImageUrl: null,
            TrailerKey: null,
            Favorite: false,
            ResumeSeconds: 0,
            Overview: null,
            BackdropUrl: null,
            LogoUrl: null,
            TrendingRank: 0,
            WatchedAtMs: 0);
        
        var heroNoArt = HomePresentationMapper.ToHeroItem(tileNoArt, 0);
        
        Assert.Null(heroNoArt.BackdropUrl);
        Assert.Null(heroNoArt.LogoUrl);
        Assert.Null(heroNoArt.TrailerKey);
        Assert.False(heroNoArt.HasTrailer);
        
        var tileMissingMeta = new HomeVodTile(
            new VodTitle(
                new VodKey(1, "missing:meta:1"),
                VodKind.Movie,
                "Missing Metadata Movie",
                "Fantasy",
                "https://host/missingmeta.mp4",
                PosterUrl: "https://img.tmdb.org/t/p/w500/meta1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/meta_backdrop1.jpg",
                Year: null,
                Rating: null,
                DurationSecs: 0,
                Plot: null),
            Episode: null,
            ItemKey: "1:missing:meta:1",
            Subtitle: "Fantasy",
            Progress: 0,
            ImageUrl: "https://img.tmdb.org/t/p/w500/meta1.jpg",
            TrailerKey: null,
            Favorite: false,
            ResumeSeconds: 0,
            Overview: null,
            BackdropUrl: "https://img.tmdb.org/t/p/w1280/meta_backdrop1.jpg",
            LogoUrl: null,
            TrendingRank: 0,
            WatchedAtMs: 0);
        
        var heroMissingMeta = HomePresentationMapper.ToHeroItem(tileMissingMeta, 0);
        
        Assert.Equal("Missing Metadata Movie", heroMissingMeta.Title);
        Assert.Equal("Fantasy", heroMissingMeta.Metadata);
        Assert.Equal(string.Empty, heroMissingMeta.Synopsis);
        Assert.Equal(string.Empty, heroMissingMeta.RatingText);
        Assert.Null(heroMissingMeta.TrailerKey);
        Assert.False(heroMissingMeta.HasTrailer);
    }
    
    [Fact]
    public void ToContentItem_Movie_PreservesAllFields()
    {
        var tile = new HomeVodTile(
            new VodTitle(
                new VodKey(1, "fav:movie:1"),
                VodKind.Movie,
                "Favorite Movie One",
                "Comedy",
                "https://host/fav1.mp4",
                PosterUrl: "https://img.tmdb.org/t/p/w500/fav1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/fav_backdrop1.jpg",
                Year: 2022,
                Rating: 8.9,
                DurationSecs: 6000,
                Plot: "A comedy movie."),
            Episode: null,
            ItemKey: "1:fav:movie:1",
            Subtitle: "2022 · Comedy",
            Progress: 0,
            ImageUrl: "https://img.tmdb.org/t/p/w500/fav1.jpg",
            TrailerKey: "trailer789",
            Favorite: true,
            ResumeSeconds: 0,
            Overview: "A comedy movie.",
            BackdropUrl: "https://img.tmdb.org/t/p/w1280/fav_backdrop1.jpg",
            LogoUrl: null,
            TrendingRank: 0,
            WatchedAtMs: 0);
        
        var item = HomePresentationMapper.ToContentItem(tile);
        
        Assert.Equal(new VodKey(1, "fav:movie:1"), item.ItemKey);
        Assert.Equal("Favorite Movie One", item.Name);
        Assert.Equal("2022 · Comedy", item.Subtitle);
        Assert.Equal("https://img.tmdb.org/t/p/w500/fav1.jpg", item.ImageUrl);
        Assert.True(item.HasRating);
        Assert.Equal("★ 8.9", item.RatingText);
        Assert.True(item.Favorite);
        Assert.Equal(VodKind.Movie, item.Kind);
        Assert.False(item.IsEpisode);
        Assert.Null(item.SeasonNumber);
        Assert.Null(item.EpisodeNumber);
    }
    
    [Fact]
    public void ToContentItem_Series_PreservesSeriesKindWithoutEpisode()
    {
        var tile = new HomeVodTile(
            new VodTitle(
                new VodKey(1, "fav:series:1"),
                VodKind.Series,
                "Favorite Series One",
                "Documentary",
                string.Empty,
                PosterUrl: "https://img.tmdb.org/t/p/w500/fav_series1.jpg",
                BackdropUrl: "https://img.tmdb.org/t/p/w1280/fav_series_backdrop1.jpg",
                Year: 2023,
                Rating: null,
                DurationSecs: 0),
            Episode: null,
            ItemKey: "1:fav:series:1",
            Subtitle: "2023 · Documentary",
            Progress: 0,
            ImageUrl: "https://img.tmdb.org/t/p/w500/fav_series1.jpg",
            TrailerKey: null,
            Favorite: true,
            ResumeSeconds: 0,
            Overview: "A documentary series.",
            BackdropUrl: "https://img.tmdb.org/t/p/w1280/fav_series_backdrop1.jpg",
            LogoUrl: null,
            TrendingRank: 0,
            WatchedAtMs: 0);
        
        var item = HomePresentationMapper.ToContentItem(tile);
        
        Assert.Equal(new VodKey(1, "fav:series:1"), item.ItemKey);
        Assert.Equal("Favorite Series One", item.Name);
        Assert.Equal(VodKind.Series, item.Kind);
        Assert.False(item.HasRating);
        Assert.Equal(string.Empty, item.RatingText);
        Assert.False(item.IsEpisode);
        Assert.Null(item.SeasonNumber);
        Assert.Null(item.EpisodeNumber);
    }
    
    [Fact]
    public void ToContentItem_Episode_PreservesEpisodeIdentityAndNumbers()
    {
        var episode = new VodEpisode(
            NativeId: "ep1",
            SeriesKey: new VodKey(1, "continue:series:1"),
            SeasonNumber: 2,
            EpisodeNumber: 5,
            Name: "Mid-Season Climax",
            StreamUrl: "https://host/cont_series_ep5.mp4",
            StillUrl: "https://img.tmdb.org/t/p/w500/cont_ep5.jpg");
        
        var tile = new HomeVodTile(
            new VodTitle(
                new VodKey(1, "continue:series:1"),
                VodKind.Series,
                "Continue Series One",
                "Crime",
                string.Empty),
            episode,
            ItemKey: "1:continue:series:1:ep1",
            Subtitle: "S2 E5",
            Progress: 66.7,
            ImageUrl: "https://img.tmdb.org/t/p/w500/cont_ep5.jpg",
            TrailerKey: null,
            Favorite: false,
            ResumeSeconds: 1800,
            Overview: "Mid-season climax episode.",
            BackdropUrl: "https://img.tmdb.org/t/p/w1280/cont_series_backdrop1.jpg",
            LogoUrl: null,
            TrendingRank: 0,
            WatchedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        
        var item = HomePresentationMapper.ToContentItem(tile);
        
        Assert.Equal("1:continue:series:1:ep1", item.ItemKey.Value);
        Assert.Equal("Mid-Season Climax", item.Name);
        Assert.Equal(VodKind.Series, item.Kind);
        Assert.True(item.IsEpisode);
        Assert.Equal(2, item.SeasonNumber);
        Assert.Equal(5, item.EpisodeNumber);
        Assert.Equal(66.7, item.Progress);
        Assert.Equal(1800, item.ResumeSeconds);
    }
    
    [Theory]
    [InlineData(0.0, 0L, 0.0, 0L)]
    [InlineData(42.5, 2700L, 42.5, 2700L)]
    [InlineData(100.0, 3661L, 100.0, 3661L)]
    [InlineData(150.0, -5L, 100.0, 0L)]
    [InlineData(-10.0, 95L, 0.0, 95L)]
    public void ToContentItem_PreservesProgressAndResumeWithinRange(
        double progress, long resumeSeconds, double expectedProgress, long expectedResume)
    {
        var tile = new HomeVodTile(
            new VodTitle(
                new VodKey(1, "test:1"),
                VodKind.Movie,
                "Test Movie",
                "Test",
                "https://example.test/test.mp4"),
            Episode: null,
            ItemKey: "1:test:1",
            Subtitle: "Test",
            Progress: progress,
            ImageUrl: null,
            TrailerKey: null,
            Favorite: false,
            ResumeSeconds: resumeSeconds,
            Overview: null,
            BackdropUrl: null,
            LogoUrl: null,
            TrendingRank: 0,
            WatchedAtMs: 0);
        
        var item = HomePresentationMapper.ToContentItem(tile);
        
        Assert.Equal(expectedProgress, item.Progress);
        Assert.Equal(expectedResume, item.ResumeSeconds);
    }
    
    [Theory]
    [InlineData(8.2, "★ 8.2")]
    [InlineData(7.0, "★ 7.0")]
    [InlineData(0.0, "")]
    [InlineData(-1.0, "")]
    public void FormatRating_FormatsKnownScoresAndBlanksUnknownOnes(double rating, string expected)
    {
        Assert.Equal(expected, HomePresentationMapper.FormatRating(rating));
    }
    
    [Fact]
    public void FormatRating_Null_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, HomePresentationMapper.FormatRating(null));
    }
    
    [Theory]
    [InlineData("abc123", "https://www.youtube.com/watch?v=abc123")]
    [InlineData("a b&c", "https://www.youtube.com/watch?v=a%20b%26c")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    public void BuildTrailerUrl_BuildsYouTubeUrlOrNull(string? trailerKey, string? expected)
    {
        Assert.Equal(expected, HomePresentationMapper.BuildTrailerUrl(trailerKey));
    }
    
    [Fact]
    public void VodKeyIdentity_IsPreservedByHeroContentAndParser()
    {
        var tile = new HomeVodTile(
            new VodTitle(
                new VodKey(42, "native-17"),
                VodKind.Movie,
                "Test Movie",
                "Test",
                "https://host/test.mp4"),
            Episode: null,
            ItemKey: "42:native-17",
            Subtitle: "Test",
            Progress: 0,
            ImageUrl: "https://example.test/poster.jpg",
            TrailerKey: null,
            Favorite: false,
            ResumeSeconds: 0,
            Overview: null,
            BackdropUrl: null,
            LogoUrl: null,
            TrendingRank: 0,
            WatchedAtMs: 0);
        
        var hero = HomePresentationMapper.ToHeroItem(tile, 0);
        var content = HomePresentationMapper.ToContentItem(tile);
        
        Assert.Equal(new VodKey(42, "native-17"), hero.ItemKey);
        Assert.Equal(new VodKey(42, "native-17"), content.ItemKey);
        Assert.Equal(new VodKey(42, "native-17"), HomePresentationMapper.ParseVodKey("42:native-17"));
        Assert.Equal("42:native-17", content.ItemKey.Value);
    }
    
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("no-separator")]
    [InlineData(":native-1")]
    [InlineData("1:")]
    [InlineData("abc:native-1")]
    public void ParseVodKey_InvalidKey_ReturnsDefault(string? itemKey)
    {
        Assert.Equal(default(VodKey), HomePresentationMapper.ParseVodKey(itemKey));
    }
    
    [Fact]
    public void ToContentRows_WithEmptyCollections_ReturnsEmptyRows()
    {
        var rows = HomePresentationMapper.ToContentRows(new HomeVodRows([], [], [], [], []));
        
        Assert.Empty(rows.KeepWatching);
        Assert.Empty(rows.FavoriteMovies);
        Assert.Empty(rows.FavoriteSeries);
        Assert.Empty(rows.ContinueWatchingMovies);
        Assert.Empty(rows.ContinueWatchingSeries);
    }
    
    [Fact]
    public void ToContentRows_PreservesServiceOrderInEveryRow()
    {
        var rows = HomePresentationMapper.ToContentRows(new HomeVodRows(
            KeepWatching:
            [
                new HomeVodTile(
                    new VodTitle(new VodKey(1, "keep-1"), VodKind.Movie, "Keep One", "Test", "https://host/1"),
                    null, "1:keep-1", "Keep One", 0, null, null, false, 0, null, null, null, 0, 0),
                new HomeVodTile(
                    new VodTitle(new VodKey(1, "keep-2"), VodKind.Movie, "Keep Two", "Test", "https://host/2"),
                    null, "1:keep-2", "Keep Two", 0, null, null, false, 0, null, null, null, 0, 0),
            ],
            ContinueMovies: [new HomeVodTile(
                new VodTitle(new VodKey(1, "continue-movie"), VodKind.Movie, "Continue Movie", "Test", "https://host/3"),
                null, "1:continue-movie", "Continue Movie", 0, null, null, false, 0, null, null, null, 0, 0)],
            ContinueSeries:
            [
                new HomeVodTile(
                    new VodTitle(new VodKey(1, "continue-series-1"), VodKind.Series, "Continue Series One", "Test", string.Empty),
                    null, "1:continue-series-1", "Continue Series One", 0, null, null, false, 0, null, null, null, 0, 0),
                new HomeVodTile(
                    new VodTitle(new VodKey(1, "continue-series-2"), VodKind.Series, "Continue Series Two", "Test", string.Empty),
                    null, "1:continue-series-2", "Continue Series Two", 0, null, null, false, 0, null, null, null, 0, 0),
            ],
            FavoriteMovies: [new HomeVodTile(
                new VodTitle(new VodKey(1, "fav-movie"), VodKind.Movie, "Favorite Movie", "Test", "https://host/4"),
                null, "1:fav-movie", "Favorite Movie", 0, null, null, false, 0, null, null, null, 0, 0)],
            FavoriteSeries: [new HomeVodTile(
                new VodTitle(new VodKey(1, "fav-series"), VodKind.Series, "Favorite Series", "Test", string.Empty),
                null, "1:fav-series", "Favorite Series", 0, null, null, false, 0, null, null, null, 0, 0)]));
        
        Assert.Equal(new[] { "Keep One", "Keep Two" }, rows.KeepWatching.Select(i => i.Name).ToArray());
        Assert.Equal(new[] { "Continue Movie" }, rows.ContinueWatchingMovies.Select(i => i.Name).ToArray());
        Assert.Equal(new[] { "Continue Series One", "Continue Series Two" }, rows.ContinueWatchingSeries.Select(i => i.Name).ToArray());
        Assert.Equal(new[] { "Favorite Movie" }, rows.FavoriteMovies.Select(i => i.Name).ToArray());
        Assert.Equal(new[] { "Favorite Series" }, rows.FavoriteSeries.Select(i => i.Name).ToArray());
    }
    
    [Fact]
    public void ToContentRows_WithDuplicateKeys_KeepsFirstOccurrenceOnly()
    {
        var rows = HomePresentationMapper.ToContentRows(new HomeVodRows(
            KeepWatching:
            [
                new HomeVodTile(
                    new VodTitle(new VodKey(1, "duplicate"), VodKind.Movie, "First", "Test", "https://host/1"),
                    null, "1:duplicate", "First", 0, null, null, false, 0, null, null, null, 0, 0),
                new HomeVodTile(
                    new VodTitle(new VodKey(1, "duplicate"), VodKind.Movie, "Second", "Test", "https://host/2"),
                    null, "1:duplicate", "Second", 0, null, null, false, 0, null, null, null, 0, 0),
            ],
            ContinueMovies: [],
            ContinueSeries: [],
            FavoriteMovies: [],
            FavoriteSeries: []));
        
        Assert.Equal(new[] { "First" }, rows.KeepWatching.Select(i => i.Name).ToArray());
    }
    
    [Fact]
    public void NullHandling_IsSafeForRowsCollectionsAndTiles()
    {
        var nullRows = HomePresentationMapper.ToContentRows(null);
        Assert.Empty(nullRows.KeepWatching);
        Assert.Empty(nullRows.FavoriteMovies);
        Assert.Empty(nullRows.FavoriteSeries);
        Assert.Empty(nullRows.ContinueWatchingMovies);
        Assert.Empty(nullRows.ContinueWatchingSeries);
        
        var nullCollections = HomePresentationMapper.ToContentRows(
            new HomeVodRows(null!, null!, null!, null!, null!));
        Assert.Empty(nullCollections.KeepWatching);
        Assert.Empty(nullCollections.ContinueWatchingMovies);
        
        var withNullTile = HomePresentationMapper.ToContentRows(new HomeVodRows(
            KeepWatching: [null!, new HomeVodTile(
                new VodTitle(new VodKey(1, "valid"), VodKind.Movie, "Valid", "Test", "https://host/valid"),
                null, "1:valid", "Valid", 0, null, null, false, 0, null, null, null, 0, 0)],
            ContinueMovies: [],
            ContinueSeries: [],
            FavoriteMovies: [],
            FavoriteSeries: []));
        Assert.Equal(new[] { "Valid" }, withNullTile.KeepWatching.Select(i => i.Name).ToArray());
        
        var tileWithoutTitle = new HomeVodTile(
            new VodTitle(
                new VodKey(1, "no-title"),
                VodKind.Movie,
                "No Title",
                "Test",
                "https://host/test.mp4"),
            null,
            "1:no-title",
            "Test",
            0,
            null,
            null,
            false,
            0,
            null,
            null,
            null,
            0,
            0);
        var content = HomePresentationMapper.ToContentItem(tileWithoutTitle);
        Assert.Equal("No Title", content.Name);
        Assert.Equal(VodKind.Movie, content.Kind);
        
        Assert.Throws<ArgumentNullException>(() => HomePresentationMapper.ToContentItem(null!));
        Assert.Throws<ArgumentNullException>(() => HomePresentationMapper.ToHeroItem(null!, 0));
    }
}