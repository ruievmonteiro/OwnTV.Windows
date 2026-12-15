using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Presentation;

namespace OwnTV.Desktop.App.Tests;

/// <summary>Tests for the immutable Home presentation models.</summary>
public sealed class HomePresentationModelsTests
{
    [Fact]
    public void HomeHeroItem_AllFields_ArePreserved()
    {
        var key = new VodKey(7, "movie-42");
        var item = new HomeHeroItem(
            Eyebrow: "#1 in Trending · Movies",
            Title: "Matchday Live",
            Metadata: "2026 · Drama · 90 min",
            Synopsis: "A full overview of the title.",
            BackdropUrl: "https://example.test/backdrop.jpg",
            LogoUrl: "https://example.test/logo.png",
            TrailerKey: "abc123",
            TrailerUrl: "https://www.youtube.com/watch?v=abc123",
            HasTrailer: true,
            Favorite: true,
            Kind: VodKind.Movie,
            TrendingRank: 1,
            ItemKey: key);

        Assert.Equal("#1 in Trending · Movies", item.Eyebrow);
        Assert.Equal("Matchday Live", item.Title);
        Assert.Equal("2026 · Drama · 90 min", item.Metadata);
        Assert.Equal("A full overview of the title.", item.Synopsis);
        Assert.Equal("https://example.test/backdrop.jpg", item.BackdropUrl);
        Assert.Equal("https://example.test/logo.png", item.LogoUrl);
        Assert.Equal("abc123", item.TrailerKey);
        Assert.Equal("https://www.youtube.com/watch?v=abc123", item.TrailerUrl);
        Assert.True(item.HasTrailer);
        Assert.True(item.Favorite);
        Assert.Equal(VodKind.Movie, item.Kind);
        Assert.Equal(1, item.TrendingRank);
        Assert.Equal(key, item.ItemKey);
    }

    [Fact]
    public void HomeHeroItem_OptionalFields_CanBeNull()
    {
        var item = new HomeHeroItem(
            Eyebrow: "Trending Series",
            Title: "Quiet Harbour",
            Metadata: "2026 · Drama",
            Synopsis: "",
            BackdropUrl: null,
            LogoUrl: null,
            TrailerKey: null,
            TrailerUrl: null,
            HasTrailer: false,
            Favorite: false,
            Kind: VodKind.Series,
            TrendingRank: 3,
            ItemKey: new VodKey(2, "series-9"));

        Assert.Null(item.BackdropUrl);
        Assert.Null(item.LogoUrl);
        Assert.Null(item.TrailerKey);
        Assert.Null(item.TrailerUrl);
        Assert.False(item.HasTrailer);
        Assert.False(item.Favorite);
        Assert.Equal(VodKind.Series, item.Kind);
    }

    [Fact]
    public void HomeContentItem_MovieSeriesAndEpisode_AreDistinguished()
    {
        var movie = ContentItem(
            key: new VodKey(1, "movie-1"),
            name: "A Movie",
            kind: VodKind.Movie,
            isEpisode: false,
            season: null,
            episode: null);
        var series = ContentItem(
            key: new VodKey(1, "series-1"),
            name: "A Series",
            kind: VodKind.Series,
            isEpisode: false,
            season: null,
            episode: null);
        var episode = ContentItem(
            key: new VodKey(1, "series-1/episode-2"),
            name: "Episode Two",
            kind: VodKind.Series,
            isEpisode: true,
            season: 1,
            episode: 2);

        Assert.Equal(VodKind.Movie, movie.Kind);
        Assert.False(movie.IsEpisode);
        Assert.Null(movie.SeasonNumber);
        Assert.Null(movie.EpisodeNumber);

        Assert.Equal(VodKind.Series, series.Kind);
        Assert.False(series.IsEpisode);
        Assert.Null(series.SeasonNumber);
        Assert.Null(series.EpisodeNumber);

        Assert.Equal(VodKind.Series, episode.Kind);
        Assert.True(episode.IsEpisode);
        Assert.Equal(1, episode.SeasonNumber);
        Assert.Equal(2, episode.EpisodeNumber);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(42.5)]
    [InlineData(100.0)]
    public void HomeContentItem_Progress_IsPreservedAsZeroToHundred(double progress)
    {
        var item = ContentItem(progress: progress);

        Assert.Equal(progress, item.Progress);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(95L)]
    [InlineData(3661L)]
    public void HomeContentItem_ResumeSeconds_ArePreserved(long resumeSeconds)
    {
        var item = ContentItem(resumeSeconds: resumeSeconds);

        Assert.Equal(resumeSeconds, item.ResumeSeconds);
    }

    [Fact]
    public void HomeContentItem_AndHero_PreserveVodKeyIdentifier()
    {
        var key = new VodKey(42, "native-17");
        var content = ContentItem(key: key);
        var hero = HeroItem(key);

        Assert.Equal(key, content.ItemKey);
        Assert.Equal(42, content.ItemKey.SourceId);
        Assert.Equal("native-17", content.ItemKey.NativeId);
        Assert.Equal("42:native-17", content.ItemKey.Value);
        Assert.Equal(key, hero.ItemKey);
    }

    [Fact]
    public void HomeContentItem_AllFields_ArePreserved()
    {
        var key = new VodKey(3, "movie-3");
        var item = new HomeContentItem(
            ItemKey: key,
            Name: "Example Movie",
            Subtitle: "54 min left",
            ImageUrl: "https://example.test/poster.jpg",
            Progress: 37.5,
            ResumeSeconds: 2700,
            HasRating: true,
            RatingText: "★ 7.7",
            Favorite: true,
            Kind: VodKind.Movie,
            IsEpisode: false,
            SeasonNumber: null,
            EpisodeNumber: null);

        Assert.Equal(key, item.ItemKey);
        Assert.Equal("Example Movie", item.Name);
        Assert.Equal("54 min left", item.Subtitle);
        Assert.Equal("https://example.test/poster.jpg", item.ImageUrl);
        Assert.Equal(37.5, item.Progress);
        Assert.Equal(2700, item.ResumeSeconds);
        Assert.True(item.HasRating);
        Assert.Equal("★ 7.7", item.RatingText);
        Assert.True(item.Favorite);
        Assert.Equal(VodKind.Movie, item.Kind);
        Assert.False(item.IsEpisode);
    }

    [Fact]
    public void HomeContentRows_AllRowTypes_ArePreserved()
    {
        var keepWatching = new[] { ContentItem(key: new VodKey(1, "keep-1"), name: "Keep Watching") };
        var favoriteMovies = new[] { ContentItem(key: new VodKey(1, "fav-movie"), name: "Favorite Movie") };
        var favoriteSeries = new[] { ContentItem(key: new VodKey(1, "fav-series"), name: "Favorite Series", kind: VodKind.Series) };
        var continueMovies = new[] { ContentItem(key: new VodKey(1, "continue-movie"), name: "Continue Movie") };
        var continueSeries = new[] { ContentItem(key: new VodKey(1, "continue-series"), name: "Continue Series", kind: VodKind.Series) };

        var rows = new HomeContentRows(
            KeepWatching: keepWatching,
            FavoriteMovies: favoriteMovies,
            FavoriteSeries: favoriteSeries,
            ContinueWatchingMovies: continueMovies,
            ContinueWatchingSeries: continueSeries);

        Assert.Same(keepWatching, rows.KeepWatching);
        Assert.Same(favoriteMovies, rows.FavoriteMovies);
        Assert.Same(favoriteSeries, rows.FavoriteSeries);
        Assert.Same(continueMovies, rows.ContinueWatchingMovies);
        Assert.Same(continueSeries, rows.ContinueWatchingSeries);
        Assert.Equal("Keep Watching", Assert.Single(rows.KeepWatching).Name);
        Assert.Equal("Favorite Movie", Assert.Single(rows.FavoriteMovies).Name);
        Assert.Equal("Favorite Series", Assert.Single(rows.FavoriteSeries).Name);
        Assert.Equal("Continue Movie", Assert.Single(rows.ContinueWatchingMovies).Name);
        Assert.Equal("Continue Series", Assert.Single(rows.ContinueWatchingSeries).Name);
    }

    [Fact]
    public void HomeViewState_LoadingTransitions_PreserveHeroesRowsAndIndex()
    {
        var heroes = new[] { HeroItem(new VodKey(1, "hero-1")) };
        var rows = new HomeContentRows(
            KeepWatching: [],
            FavoriteMovies: [],
            FavoriteSeries: [],
            ContinueWatchingMovies: [],
            ContinueWatchingSeries: []);

        var idle = new HomeViewState(
            HeroState: HomeLoadingState.Idle,
            RowsState: HomeLoadingState.Idle,
            ErrorMessage: null,
            Heroes: heroes,
            Rows: null,
            ActiveHeroIndex: 0);

        var loading = idle with
        {
            HeroState = HomeLoadingState.Loading,
            RowsState = HomeLoadingState.Loading,
        };

        var loaded = loading with
        {
            HeroState = HomeLoadingState.Loaded,
            RowsState = HomeLoadingState.Loaded,
            Rows = rows,
        };

        var error = loaded with
        {
            HeroState = HomeLoadingState.Error,
            RowsState = HomeLoadingState.Error,
            ErrorMessage = "Could not load Home.",
            ActiveHeroIndex = 0,
        };

        Assert.Equal(HomeLoadingState.Idle, idle.HeroState);
        Assert.Equal(HomeLoadingState.Idle, idle.RowsState);
        Assert.Null(idle.Rows);

        Assert.Equal(HomeLoadingState.Loading, loading.HeroState);
        Assert.Equal(HomeLoadingState.Loading, loading.RowsState);

        Assert.Equal(HomeLoadingState.Loaded, loaded.HeroState);
        Assert.Equal(HomeLoadingState.Loaded, loaded.RowsState);
        Assert.Same(rows, loaded.Rows);
        Assert.Same(heroes, loaded.Heroes);
        Assert.Null(loaded.ErrorMessage);

        Assert.Equal(HomeLoadingState.Error, error.HeroState);
        Assert.Equal(HomeLoadingState.Error, error.RowsState);
        Assert.Equal("Could not load Home.", error.ErrorMessage);
        Assert.Same(heroes, error.Heroes);
        Assert.Same(rows, error.Rows);
        Assert.Equal(0, error.ActiveHeroIndex);
    }

    private static HomeHeroItem HeroItem(VodKey key) =>
        new(
            Eyebrow: "#1 in Trending",
            Title: "Hero Title",
            Metadata: "2026 · Drama",
            Synopsis: "Synopsis",
            BackdropUrl: null,
            LogoUrl: null,
            TrailerKey: null,
            TrailerUrl: null,
            HasTrailer: false,
            Favorite: false,
            Kind: VodKind.Movie,
            TrendingRank: 1,
            ItemKey: key);

    private static HomeContentItem ContentItem(
        VodKey? key = null,
        string name = "Example",
        string subtitle = "2026 · Drama",
        string? imageUrl = "https://example.test/poster.jpg",
        double progress = 0,
        long resumeSeconds = 0,
        bool hasRating = false,
        string ratingText = "",
        bool favorite = false,
        VodKind kind = VodKind.Movie,
        bool isEpisode = false,
        int? season = null,
        int? episode = null) =>
        new(
            ItemKey: key ?? new VodKey(1, "example-1"),
            Name: name,
            Subtitle: subtitle,
            ImageUrl: imageUrl,
            Progress: progress,
            ResumeSeconds: resumeSeconds,
            HasRating: hasRating,
            RatingText: ratingText,
            Favorite: favorite,
            Kind: kind,
            IsEpisode: isEpisode,
            SeasonNumber: season,
            EpisodeNumber: episode);
}
