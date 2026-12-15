using System.Windows;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Presentation;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Isolated, opt-in adaptive-shell prototype. Mock labels and navigation only: this window
/// holds no services, subscriptions or playback, and does not navigate to production views.
/// It keeps only the window chrome; the approved Home content
/// (hero carousel, content rows and their mock artwork) was extracted verbatim into
/// <see cref="HomeView"/>, the navigation rail (V-02) into <see cref="NavigationRail"/>
/// and the top bar (V-03) into <see cref="TopBar"/>, all hosted here via <see cref="AdaptiveShell"/>.
/// Responsiveness is driven by the window's available width in DIPs (ActualWidth) using Grid Auto/* sizing only — no
/// proportional window-fraction scaling; the width is forwarded to
/// <see cref="HomeView.UpdateResponsiveLayout"/> as before extraction.
/// </summary>
public partial class AdaptiveShellPreviewWindow : Window
{
    /// <summary>Identifies the <see cref="ActiveNavigationItem"/> dependency property.</summary>
    public static readonly DependencyProperty ActiveNavigationItemProperty = DependencyProperty.Register(
        nameof(ActiveNavigationItem),
        typeof(NavigationItem),
        typeof(AdaptiveShellPreviewWindow),
        new FrameworkPropertyMetadata(NavigationItem.Home));

    /// <summary>
    /// Mock active destination bound to <see cref="NavigationRail.ActiveItem"/>; the rail
    /// requests changes via <see cref="NavigationRail.NavigationRequested"/> and this handler
    /// only updates the selection — no production navigation services are connected.
    /// </summary>
    public NavigationItem ActiveNavigationItem
    {
        get => (NavigationItem)GetValue(ActiveNavigationItemProperty);
        set => SetValue(ActiveNavigationItemProperty, value);
    }

    private HomeView? HomeViewHost => AdaptiveShellHost.Content as HomeView;

    public AdaptiveShellPreviewWindow()
    {
        InitializeComponent();
        // Mock preview data, injected as presentation models: HomeView binds to these exactly as
        // a future presentation layer would (Heroes/ContentRows DPs via MockHeroes/MockContentRows).
        // Artwork tokens (mock://wide/<n>, mock://tall/<n>) resolve to the preview's read-only
        // local pools through HeroBackdropConverter — no network or database is touched.
        if (HomeViewHost is { } homeView)
        {
            // Home interaction events are mock-only in this preview: no-op handlers, exactly
            // like the TopBar actions below; a production shell would own the behaviour.
            homeView.HeroActionRequested += OnHomeHeroActionRequested;
            homeView.ContentActionRequested += OnHomeContentActionRequested;
            homeView.HeroIndexChanged += OnHomeHeroIndexChanged;
            homeView.MockHeroes = CreateMockHeroes();
            homeView.MockContentRows = CreateMockContentRows();
        }

        Loaded += (_, _) => HomeViewHost?.UpdateResponsiveLayout(ActualWidth);
        Closed += (_, _) => HomeViewHost?.StopHeroAutoAdvance();
        SizeChanged += (_, _) => HomeViewHost?.UpdateResponsiveLayout(ActualWidth);
    }

    private void OnNavigationRequested(object? sender, NavigationItem item) =>
        ActiveNavigationItem = item;

    // Top-bar actions are mock-only in this preview: the handlers record no state and
    // connect no services; a production shell would own the resulting behaviour.
    private void OnHomeHeroActionRequested(object? sender, HomeHeroActionEventArgs e) { }
    private void OnHomeContentActionRequested(object? sender, HomeContentActionEventArgs e) { }
    private void OnHomeHeroIndexChanged(object? sender, HomeHeroIndexChangedEventArgs e) { }
    private void OnTopBarPlaylistClicked(object? sender, EventArgs e) { }
    private void OnTopBarCastClicked(object? sender, EventArgs e) { }
    private void OnTopBarPlaylistPickerClicked(object? sender, EventArgs e) { }
    private void OnTopBarNotificationsClicked(object? sender, EventArgs e) { }
    private void OnTopBarMoreClicked(object? sender, EventArgs e) { }

    // Mock hero items: the exact strings/artwork slots the preview showed before binding
    // (wide artwork indices 0..2, ratings 7.7/8.1/7.3). Labels are neutral mock titles.
    private static IReadOnlyList<HomeHeroItem> CreateMockHeroes() =>
    [
        MockHero(
            nativeId: "mock-hero-1",
            eyebrow: "#1 in Trending · Movies",
            title: "Matchday Live",
            metadata: "2026 · Drama · 90 min",
            ratingText: "7.7",
            synopsis: "Live coverage, studio analysis and highlights — the big match, all in one place, with experts breaking down every key moment as it happens.",
            backdropUrl: "mock://wide/0",
            trendingRank: 1),
        MockHero(
            nativeId: "mock-hero-2",
            eyebrow: "#2 in Trending · Movies",
            title: "Harbour Nights",
            metadata: "2026 · Thriller · 1h 58m",
            ratingText: "8.1",
            synopsis: "A harbour city after dark, where old loyalties surface and a quiet investigation starts to unravel a much bigger scheme.",
            backdropUrl: "mock://wide/1",
            trendingRank: 2),
        MockHero(
            nativeId: "mock-hero-3",
            eyebrow: "#3 in Trending · Movies",
            title: "Northern Signal",
            metadata: "2025 · Mystery · 2h 05m",
            ratingText: "7.3",
            synopsis: "A faint signal from the north draws a small crew into a mystery that none of them expected to find.",
            backdropUrl: "mock://wide/2",
            trendingRank: 3),
    ];

    private static HomeHeroItem MockHero(
        string nativeId, string eyebrow, string title, string metadata, string ratingText,
        string synopsis, string backdropUrl, int trendingRank) =>
        new(
            Eyebrow: eyebrow,
            Title: title,
            Metadata: metadata,
            Synopsis: synopsis,
            BackdropUrl: backdropUrl,
            LogoUrl: null,
            TrailerKey: null,
            TrailerUrl: null,
            HasTrailer: true,
            Favorite: false,
            Kind: VodKind.Movie,
            TrendingRank: trendingRank,
            ItemKey: new VodKey(0, nativeId),
            RatingText: ratingText);

    // Mock rows: the exact cards/progress/ratings the preview showed before binding
    // (keep-watching stills at 40/75/15/90% of 190, favorite posters rated 8.2/7.0,
    // continue-movie poster at 50% of 104). ContinueWatchingSeries stays empty, so its row
    // collapses and the approved layout is unchanged.
    private static HomeContentRows CreateMockContentRows() =>
        new(
            KeepWatching:
            [
                MockContent("mock-keep-1", "Harbour Nights", "54 min left", "mock://wide/1", progress: 40),
                MockContent("mock-keep-2", "City in Motion", "31 min left", "mock://wide/2", progress: 75),
                MockContent("mock-keep-3", "Northern Signal", "1 h 42 min left", "mock://wide/3", progress: 15),
                MockContent("mock-keep-4", "The Last Reel", "12 min left", "mock://wide/4", progress: 90),
            ],
            FavoriteMovies:
            [
                MockContent("mock-fav-movie-1", "Paper Moon Rivers", "", "mock://tall/1", hasRating: true, ratingText: "8.2"),
            ],
            FavoriteSeries:
            [
                MockContent("mock-fav-series-1", "Static Bloom", "", "mock://tall/2", hasRating: true, ratingText: "7.0", kind: VodKind.Series),
            ],
            ContinueWatchingMovies:
            [
                MockContent("mock-continue-movie-1", "Ferrovia", "", "mock://tall/3", progress: 50),
            ],
            ContinueWatchingSeries: []);

    private static HomeContentItem MockContent(
        string nativeId, string name, string subtitle, string? imageUrl,
        double progress = 0, bool hasRating = false, string ratingText = "", VodKind kind = VodKind.Movie) =>
        new(
            ItemKey: new VodKey(0, nativeId),
            Name: name,
            Subtitle: subtitle,
            ImageUrl: imageUrl,
            Progress: progress,
            ResumeSeconds: 0,
            HasRating: hasRating,
            RatingText: ratingText,
            Favorite: false,
            Kind: kind,
            IsEpisode: false,
            SeasonNumber: null,
            EpisodeNumber: null);

    /// <summary>Diagnostic for tests/capture: the currently shown hero item (delegates to <see cref="HomeView"/>).</summary>
    internal int HeroIndex => HomeViewHost?.HeroIndex ?? 0;

    // Mirrors HomeScreen's `paused = trendingMenu != null || infoFor != null || menuFor != null`
    // (a sheet/menu is open). The preview has no sheets, so this is exposed as an internal flag only.
    internal bool HeroAutoAdvancePaused
    {
        get => HomeViewHost?.HeroAutoAdvancePaused ?? false;
        set { if (HomeViewHost != null) HomeViewHost.HeroAutoAdvancePaused = value; }
    }

    /// <summary>
    /// Off-screen capture hook (see AdaptiveShellCapture): delegates to <see cref="HomeView"/>,
    /// which loads artwork and applies the responsive layout for an explicit DIP width,
    /// without showing the window. Preview-only; normal display uses Loaded and SizeChanged
    /// forwarding as before.
    /// </summary>
    internal void PrepareForOffScreenCapture(double widthDip) => PrepareForOffScreenCapture(widthDip, 0);

    internal void PrepareForOffScreenCapture(double widthDip, int heroIndex) =>
        HomeViewHost?.PrepareForOffScreenCapture(widthDip, heroIndex);
}
