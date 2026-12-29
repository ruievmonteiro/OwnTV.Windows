using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Desktop.App.Views;

namespace OwnTV.Desktop.App.Tests;

/// <summary>Tests for the pure production-to-presentation Home mapping.</summary>
public sealed class HomePresentationMapperTests
{
    [Fact]
    public void ToHeroItem_WithAllFields_PreservesEveryField()
    {
        var tile = CreateTile(
            itemKey: "7:movie-42",
            name: "Matchday Live",
            rating: 7.7,
            plot: "Provider plot.",
            subtitle: "2026 · Drama",
            trailerKey: "abc123",
            favorite: true,
            overview: "A full overview of the title.",
            backdropUrl: "https://example.test/backdrop.jpg",
            logoUrl: "https://example.test/logo.png",
            trendingRank: 4);

        var hero = HomePresentationMapper.ToHeroItem(tile, index: 0, eyebrow: "Now trending");

        Assert.Equal("Now trending", hero.Eyebrow);
        Assert.Equal("Matchday Live", hero.Title);
        Assert.Equal("2026 · Drama", hero.Metadata);
        Assert.Equal("A full overview of the title.", hero.Synopsis);
        Assert.Equal("https://example.test/backdrop.jpg", hero.BackdropUrl);
        Assert.Equal("https://example.test/logo.png", hero.LogoUrl);
        Assert.Equal("abc123", hero.TrailerKey);
        Assert.Equal("https://www.youtube.com/watch?v=abc123", hero.TrailerUrl);
        Assert.True(hero.HasTrailer);
        Assert.True(hero.Favorite);
        Assert.Equal(VodKind.Movie, hero.Kind);
        Assert.Equal(4, hero.TrendingRank);
        Assert.Equal(new VodKey(7, "movie-42"), hero.ItemKey);
        Assert.Equal("7:movie-42", hero.ItemKey.Value);
        Assert.Equal("7.7", hero.RatingText);
    }

    [Fact]
    public void ToHeroItem_WithMissingOptionalFields_UsesSafeFallbacks()
    {
        var tile = CreateTile(
            itemKey: "2:series-9",
            kind: VodKind.Series,
            name: "Quiet Harbour",
            rating: null,
            plot: "Only the provider plot.",
            subtitle: "2026 · Drama",
            imageUrl: "https://example.test/poster.jpg",
            trailerKey: null,
            favorite: false,
            overview: null,
            backdropUrl: null,
            logoUrl: null,
            trendingRank: 0);

        var hero = HomePresentationMapper.ToHeroItem(tile, index: 2);

        // No stored rank and no caller eyebrow: "#N in Trending · Series" with N = index + 1,
        // matching the production hero eyebrow.
        Assert.Equal("#3 in Trending · Series", hero.Eyebrow);
        Assert.Equal("Quiet Harbour", hero.Title);
        Assert.Equal("Only the provider plot.", hero.Synopsis);
        // No backdrop metadata: fall back to the tile artwork, as the production hero does.
        Assert.Equal("https://example.test/poster.jpg", hero.BackdropUrl);
        Assert.Null(hero.LogoUrl);
        Assert.Null(hero.TrailerKey);
        Assert.Null(hero.TrailerUrl);
        Assert.False(hero.HasTrailer);
        Assert.False(hero.Favorite);
        Assert.Equal(VodKind.Series, hero.Kind);
        // No stored rank: the carousel position (index + 1) is the fallback rank.
        Assert.Equal(3, hero.TrendingRank);
        Assert.Equal(new VodKey(2, "series-9"), hero.ItemKey);
        Assert.Equal(string.Empty, hero.RatingText);
    }

    [Fact]
    public void ToHeroItem_WithoutSynopsisOrPlot_ReturnsEmptySynopsis()
    {
        var tile = CreateTile(plot: null, overview: "   ");

        var hero = HomePresentationMapper.ToHeroItem(tile, index: 0);

        Assert.Equal(string.Empty, hero.Synopsis);
    }

    [Fact]
    public void ToHeroItem_WithStoredTrendingRank_UsesRankInDefaultEyebrow()
    {
        var tile = CreateTile(kind: VodKind.Series, trendingRank: 27);

        var hero = HomePresentationMapper.ToHeroItem(tile, index: 0);

        Assert.Equal(27, hero.TrendingRank);
        Assert.Equal("#27 in Trending · Series", hero.Eyebrow);
    }

    [Fact]
    public void ToContentItem_Movie_PreservesAllFields()
    {
        var tile = CreateTile(
            itemKey: "1:movie-1",
            name: "A Movie",
            rating: 8.2,
            subtitle: "2026 · Comedy",
            favorite: true);

        var item = HomePresentationMapper.ToContentItem(tile);

        Assert.Equal(new VodKey(1, "movie-1"), item.ItemKey);
        Assert.Equal("A Movie", item.Name);
        Assert.Equal("2026 · Comedy", item.Subtitle);
        Assert.Equal("https://example.test/poster.jpg", item.ImageUrl);
        Assert.True(item.HasRating);
        Assert.Equal("8.2", item.RatingText);
        Assert.True(item.Favorite);
        Assert.Equal(VodKind.Movie, item.Kind);
        Assert.False(item.IsEpisode);
        Assert.Null(item.SeasonNumber);
        Assert.Null(item.EpisodeNumber);
    }

    [Fact]
    public void ToContentItem_Series_PreservesSeriesKindWithoutEpisode()
    {
        var tile = CreateTile(
            itemKey: "1:series-1",
            kind: VodKind.Series,
            name: "A Series",
            rating: null);

        var item = HomePresentationMapper.ToContentItem(tile);

        Assert.Equal(new VodKey(1, "series-1"), item.ItemKey);
        Assert.Equal("A Series", item.Name);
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
            NativeId: "ep-2",
            SeriesKey: new VodKey(1, "series-1"),
            SeasonNumber: 1,
            EpisodeNumber: 2,
            Name: "Episode Two",
            StreamUrl: "https://example.test/episode-2");
        var tile = CreateTile(
            itemKey: "1:series-1:ep-2",
            kind: VodKind.Series,
            name: "A Series",
            subtitle: "S1 E2",
            episode: episode,
            titleKey: new VodKey(1, "series-1"));

        var item = HomePresentationMapper.ToContentItem(tile);

        Assert.Equal("1:series-1:ep-2", item.ItemKey.Value);
        Assert.Equal("Episode Two", item.Name);
        Assert.Equal(VodKind.Series, item.Kind);
        Assert.True(item.IsEpisode);
        Assert.Equal(1, item.SeasonNumber);
        Assert.Equal(2, item.EpisodeNumber);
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
        var tile = CreateTile(progress: progress, resumeSeconds: resumeSeconds);

        var item = HomePresentationMapper.ToContentItem(tile);

        Assert.Equal(expectedProgress, item.Progress);
        Assert.Equal(expectedResume, item.ResumeSeconds);
    }

    [Theory]
    [InlineData(8.2, "8.2")]
    [InlineData(7.0, "7.0")]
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

    [Fact]
    public void HomeVodCard_RatingValueText_PlainWhileLegacyRatingTextKeepsStar()
    {
        var rated = new HomeVodCard(CreateTile(rating: 8.5));
        Assert.Equal("★ 8.5", rated.RatingText);
        Assert.Equal("8.5", rated.RatingValueText);

        var unrated = new HomeVodCard(CreateTile());
        Assert.Equal(string.Empty, unrated.RatingText);
        Assert.Equal(string.Empty, unrated.RatingValueText);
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
        var tile = CreateTile(itemKey: "42:native-17");

        var hero = HomePresentationMapper.ToHeroItem(tile, index: 0);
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
                CreateTile(itemKey: "1:keep-1", name: "Keep One"),
                CreateTile(itemKey: "1:keep-2", name: "Keep Two"),
            ],
            ContinueMovies: [CreateTile(itemKey: "1:continue-movie", name: "Continue Movie")],
            ContinueSeries:
            [
                CreateTile(itemKey: "1:continue-series-1", kind: VodKind.Series, name: "Continue Series One"),
                CreateTile(itemKey: "1:continue-series-2", kind: VodKind.Series, name: "Continue Series Two"),
            ],
            FavoriteMovies: [CreateTile(itemKey: "1:fav-movie", name: "Favorite Movie")],
            FavoriteSeries: [CreateTile(itemKey: "1:fav-series", kind: VodKind.Series, name: "Favorite Series")]));

        Assert.Equal(new[] { "Keep One", "Keep Two" }, Names(rows.KeepWatching));
        Assert.Equal(new[] { "Continue Movie" }, Names(rows.ContinueWatchingMovies));
        Assert.Equal(new[] { "Continue Series One", "Continue Series Two" }, Names(rows.ContinueWatchingSeries));
        Assert.Equal(new[] { "Favorite Movie" }, Names(rows.FavoriteMovies));
        Assert.Equal(new[] { "Favorite Series" }, Names(rows.FavoriteSeries));
    }

    [Fact]
    public void ToContentRows_WithDuplicateKeys_KeepsFirstOccurrenceOnly()
    {
        var rows = HomePresentationMapper.ToContentRows(new HomeVodRows(
            KeepWatching:
            [
                CreateTile(itemKey: "1:duplicate", name: "First"),
                CreateTile(itemKey: "1:duplicate", name: "Second"),
            ],
            ContinueMovies: [],
            ContinueSeries: [],
            FavoriteMovies: [],
            FavoriteSeries: []));

        Assert.Equal(new[] { "First" }, Names(rows.KeepWatching));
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
            KeepWatching: [null!, CreateTile(itemKey: "1:valid", name: "Valid")],
            ContinueMovies: [],
            ContinueSeries: [],
            FavoriteMovies: [],
            FavoriteSeries: []));
        Assert.Equal(new[] { "Valid" }, Names(withNullTile.KeepWatching));

        var tileWithoutTitle = CreateTile() with { Title = null! };
        var content = HomePresentationMapper.ToContentItem(tileWithoutTitle);
        Assert.Equal(string.Empty, content.Name);
        Assert.Equal(VodKind.Movie, content.Kind);

        Assert.Throws<ArgumentNullException>(() => HomePresentationMapper.ToContentItem(null!));
        Assert.Throws<ArgumentNullException>(() => HomePresentationMapper.ToHeroItem(null!, 0));
    }

    private static string[] Names(IReadOnlyList<HomeContentItem> items) =>
        items.Select(item => item.Name).ToArray();

    private static HomeVodTile CreateTile(
        string itemKey = "1:movie-1",
        VodKind kind = VodKind.Movie,
        string name = "Example Movie",
        double? rating = null,
        string? plot = null,
        VodEpisode? episode = null,
        string subtitle = "2026 · Drama",
        double progress = 0,
        string? imageUrl = "https://example.test/poster.jpg",
        string? trailerKey = null,
        bool favorite = false,
        long resumeSeconds = 0,
        string? overview = null,
        string? backdropUrl = null,
        string? logoUrl = null,
        int trendingRank = 0,
        VodKey? titleKey = null)
    {
        var title = new VodTitle(
            titleKey ?? HomePresentationMapper.ParseVodKey(itemKey),
            kind,
            name,
            CategoryName: "Drama",
            StreamUrl: "https://example.test/stream",
            PosterUrl: imageUrl,
            BackdropUrl: backdropUrl,
            Year: 2026,
            Rating: rating,
            Plot: plot);
        return new HomeVodTile(
            title,
            episode,
            itemKey,
            subtitle,
            progress,
            imageUrl,
            trailerKey,
            favorite,
            resumeSeconds,
            overview,
            backdropUrl,
            logoUrl,
            trendingRank);
    }
}
