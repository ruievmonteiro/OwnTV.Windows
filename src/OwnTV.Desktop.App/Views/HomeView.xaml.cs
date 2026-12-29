using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Desktop.App.Theming;
using Image = System.Windows.Controls.Image;
using Button = System.Windows.Controls.Button;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Extracted approved Home page from <see cref="AdaptiveShellPreviewWindow"/> (V-01..V-15):
/// greeting header, hero carousel, content rows and mock lower panels. Mock labels only:
/// this control holds no services, subscriptions or playback. Artwork, when shown, is
/// read-only cached imagery under neutral mock labels (see
/// <see cref="AdaptiveShellPreviewArtwork"/>); no database or network is used.
/// The host window owns the rail/top bar and forwards its DIP width to
/// <see cref="UpdateResponsiveLayout"/> (hero Trailer label + wide-only detail pane);
/// <see cref="PrepareForOffScreenCapture"/> is the off-screen capture hook for tests.
/// </summary>
public partial class HomeView : UserControl
{
    // Provisional breakpoints, in WPF DIPs (not physical pixels), measured against the
    // host window width as before extraction. Tune after manual checks at 900x600,
    // 1280x720, 1600x900, 1920x1080 and 100/125/150% scaling. The rail itself is fixed
    // (Android tablet StageRail has no compact mode) and the content rows scroll
    // horizontally at every width, so only the hero Trailer label (V-04: it shortens
    // when space is tight) and the wide-only detail pane react.
    internal const double ShowsFullTrailerLabelAtDip = 1100;
    private const double ShowsDetailPaneAtDip = 1440;

    // Stable focus identifiers (Step 7): hero action Tags in XAML and content-section ids
    // derived from the row ScrollViewer instances — never from item order or position.
    internal const string HeroActionPlay = "Play";
    internal const string HeroActionTrailer = "Trailer";
    internal const string HeroActionVersions = "Versions";
    internal const string HeroActionDetails = "Details";
    internal const string HeroActionFavorite = "Favorite";

    internal const string ContentSectionKeepWatching = "KeepWatching";
    internal const string ContentSectionFavoriteMovies = "FavoriteMovies";
    internal const string ContentSectionFavoriteSeries = "FavoriteSeries";
    internal const string ContentSectionContinueMovies = "ContinueMovies";
    internal const string ContentSectionContinueSeries = "ContinueSeries";

    private static readonly GridLength HiddenColumn = new(0, GridUnitType.Star);

    // V-04/V-15 hero pager: mirrors Android TrendingHero.kt — auto-advance every 10s, paused
    // only while the hero is pressed (touching) or a sheet/menu is open (paused); hovering the
    // hero does not pause. The backdrop follows the shown item through binding: the hero copy and
    // backdrop bind to Heroes[ActiveHeroIndex], so ShowHeroItem only updates carousel state and
    // the ActiveHeroIndex DP (plus pager dots), never element text/artwork directly.

    /// <summary>Hero carousel items from the presentation layer (the preview injects mock items).</summary>
    public static readonly DependencyProperty HeroesProperty = DependencyProperty.Register(
        nameof(Heroes), typeof(IReadOnlyList<HomeHeroItem>), typeof(HomeView),
        new FrameworkPropertyMetadata(Array.Empty<HomeHeroItem>(), OnHeroesChanged));

    /// <summary>Content rows from the presentation layer (the preview injects mock rows).</summary>
    public static readonly DependencyProperty ContentRowsProperty = DependencyProperty.Register(
        nameof(ContentRows), typeof(HomeContentRows), typeof(HomeView),
        new FrameworkPropertyMetadata(
            new HomeContentRows(Array.Empty<HomeContentItem>(), Array.Empty<HomeContentItem>(), Array.Empty<HomeContentItem>(), Array.Empty<HomeContentItem>(), Array.Empty<HomeContentItem>()),
            OnContentRowsChanged));

    /// <summary>
    /// Whether the mock-only preview chrome is shown (the "MOCK DATA" chip, the static
    /// Live-now mock panel and the isolated-preview footer). Defaults to true so the
    /// deterministic <see cref="AdaptiveShellPreviewWindow"/> mock preview is unchanged;
    /// real-data hosts (<see cref="RealHomeIntegrationWindow"/>) set it to false because
    /// this control has no live-channel presentation model to show instead.
    /// </summary>
    public static readonly DependencyProperty ShowMockChromeProperty = DependencyProperty.Register(
        nameof(ShowMockChrome), typeof(bool), typeof(HomeView),
        new FrameworkPropertyMetadata(true, OnShowMockChromeChanged));

    /// <summary>Index of the shown hero item; two-way so the carousel and bindings stay in sync.</summary>
    public static readonly DependencyProperty ActiveHeroIndexProperty = DependencyProperty.Register(
        nameof(ActiveHeroIndex), typeof(int), typeof(HomeView),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnActiveHeroIndexChanged));

    /// <summary>
    /// The hero item at <see cref="ActiveHeroIndex"/>, kept in sync by code-behind. WPF binding
    /// paths cannot evaluate a dynamic indexer (Heroes[ActiveHeroIndex] resolves the literal
    /// name, leaving the hero blank — verified by off-screen capture), so the hero copy/backdrop
    /// bind to this property, which always equals Heroes[ActiveHeroIndex].
    /// </summary>
    public static readonly DependencyProperty ActiveHeroProperty = DependencyProperty.Register(
        nameof(ActiveHero), typeof(HomeHeroItem), typeof(HomeView),
        new FrameworkPropertyMetadata(null));

    /// <summary>Loading lifecycle of the hero section (empty/loading/error visuals bind to it).</summary>
    public static readonly DependencyProperty HeroLoadingStateProperty = DependencyProperty.Register(
        nameof(HeroLoadingState), typeof(HomeLoadingState), typeof(HomeView),
        new FrameworkPropertyMetadata(HomeLoadingState.Idle, OnHeroLoadingStateChanged));

    /// <summary>Loading lifecycle of the content rows (loading/error visuals bind to it).</summary>
    public static readonly DependencyProperty RowsLoadingStateProperty = DependencyProperty.Register(
        nameof(RowsLoadingState), typeof(HomeLoadingState), typeof(HomeView),
        new FrameworkPropertyMetadata(HomeLoadingState.Idle));

    /// <summary>Error message shown above the content rows; null/empty hides the error banner.</summary>
    public static readonly DependencyProperty ErrorMessageProperty = DependencyProperty.Register(
        nameof(ErrorMessage), typeof(string), typeof(HomeView),
        new FrameworkPropertyMetadata(null));

    /// <summary>
    /// Host width in DIPs forwarded by <see cref="UpdateResponsiveLayout(double)"/>; the hero
    /// Trailer label binds to it (with the active hero's HasTrailer) via TrailerLabelConverter.
    /// </summary>
    public static readonly DependencyProperty AvailableWidthDipProperty = DependencyProperty.Register(
        nameof(AvailableWidthDip), typeof(double), typeof(HomeView),
        new FrameworkPropertyMetadata(0d));

    /// <summary>Keep-watching still width in DIP (mock default 190; real mode: normalized 114).</summary>
    public static readonly DependencyProperty StillCardWidthDipProperty = DependencyProperty.Register(
        nameof(StillCardWidthDip), typeof(double), typeof(HomeView),
        new FrameworkPropertyMetadata(190d));

    /// <summary>Keep-watching still height in DIP (16:9 of <see cref="StillCardWidthDip"/>).</summary>
    public static readonly DependencyProperty StillCardHeightDipProperty = DependencyProperty.Register(
        nameof(StillCardHeightDip), typeof(double), typeof(HomeView),
        new FrameworkPropertyMetadata(106.875d));

    /// <summary>Poster card width in DIP (mock default 104; real mode: normalized 62.4).</summary>
    public static readonly DependencyProperty PosterCardWidthDipProperty = DependencyProperty.Register(
        nameof(PosterCardWidthDip), typeof(double), typeof(HomeView),
        new FrameworkPropertyMetadata(104d));

    /// <summary>Poster card height in DIP (2:3 of <see cref="PosterCardWidthDip"/>).</summary>
    public static readonly DependencyProperty PosterCardHeightDipProperty = DependencyProperty.Register(
        nameof(PosterCardHeightDip), typeof(double), typeof(HomeView),
        new FrameworkPropertyMetadata(156d));

    /// <summary>Keep-watching still width in DIP bound by the card templates.</summary>
    public double StillCardWidthDip
    {
        get => (double)GetValue(StillCardWidthDipProperty);
        set => SetValue(StillCardWidthDipProperty, value);
    }

    /// <summary>Keep-watching still height in DIP bound by the card templates.</summary>
    public double StillCardHeightDip
    {
        get => (double)GetValue(StillCardHeightDipProperty);
        set => SetValue(StillCardHeightDipProperty, value);
    }

    /// <summary>Poster card width in DIP bound by the card templates.</summary>
    public double PosterCardWidthDip
    {
        get => (double)GetValue(PosterCardWidthDipProperty);
        set => SetValue(PosterCardWidthDipProperty, value);
    }

    /// <summary>Poster card height in DIP bound by the card templates.</summary>
    public double PosterCardHeightDip
    {
        get => (double)GetValue(PosterCardHeightDipProperty);
        set => SetValue(PosterCardHeightDipProperty, value);
    }

    /// <summary>Preview-only mock heroes: setting this forwards the items to <see cref="Heroes"/>.</summary>
    public static readonly DependencyProperty MockHeroesProperty = DependencyProperty.Register(
        nameof(MockHeroes), typeof(IReadOnlyList<HomeHeroItem>), typeof(HomeView),
        new FrameworkPropertyMetadata(null, OnMockHeroesChanged));

    /// <summary>Preview-only mock rows: setting this forwards the rows to <see cref="ContentRows"/>.</summary>
    public static readonly DependencyProperty MockContentRowsProperty = DependencyProperty.Register(
        nameof(MockContentRows), typeof(HomeContentRows), typeof(HomeView),
        new FrameworkPropertyMetadata(null, OnMockContentRowsChanged));

    /// <summary>Hero carousel items bound by the hero section.</summary>
    public IReadOnlyList<HomeHeroItem> Heroes
    {
        get => (IReadOnlyList<HomeHeroItem>)GetValue(HeroesProperty);
        set => SetValue(HeroesProperty, value);
    }

    /// <summary>Content rows bound by the ItemsControls below the hero.</summary>
    public HomeContentRows? ContentRows
    {
        get => (HomeContentRows?)GetValue(ContentRowsProperty);
        set => SetValue(ContentRowsProperty, value);
    }

    /// <summary>True in the mock preview; false hides all mock-only chrome (see <see cref="ShowMockChromeProperty"/>).</summary>
    public bool ShowMockChrome
    {
        get => (bool)GetValue(ShowMockChromeProperty);
        set => SetValue(ShowMockChromeProperty, value);
    }

    /// <summary>Index of the shown hero item (two-way; drives the ActiveHero binding source).</summary>
    public int ActiveHeroIndex
    {
        get => (int)GetValue(ActiveHeroIndexProperty);
        set => SetValue(ActiveHeroIndexProperty, value);
    }

    /// <summary>Heroes[ActiveHeroIndex], synced whenever the index or the collection changes.</summary>
    internal HomeHeroItem? ActiveHero
    {
        get => (HomeHeroItem?)GetValue(ActiveHeroProperty);
        set => SetValue(ActiveHeroProperty, value);
    }

    /// <summary>Loading lifecycle of the hero section.</summary>
    public HomeLoadingState HeroLoadingState
    {
        get => (HomeLoadingState)GetValue(HeroLoadingStateProperty);
        set => SetValue(HeroLoadingStateProperty, value);
    }

    /// <summary>Loading lifecycle of the content rows.</summary>
    public HomeLoadingState RowsLoadingState
    {
        get => (HomeLoadingState)GetValue(RowsLoadingStateProperty);
        set => SetValue(RowsLoadingStateProperty, value);
    }

    /// <summary>Error message for the rows error banner; null/empty hides it.</summary>
    public string? ErrorMessage
    {
        get => (string?)GetValue(ErrorMessageProperty);
        set => SetValue(ErrorMessageProperty, value);
    }

    /// <summary>Host width in DIPs last forwarded by <see cref="UpdateResponsiveLayout(double)"/>.</summary>
    public double AvailableWidthDip
    {
        get => (double)GetValue(AvailableWidthDipProperty);
        set => SetValue(AvailableWidthDipProperty, value);
    }

    // Preview-only injection point (AdaptiveShellPreviewWindow): mock items are forwarded to the
    // bindable Heroes/ContentRows properties above, so the XAML has a single binding path whether
    // the data comes from the mock preview or a future presentation layer.
    internal IReadOnlyList<HomeHeroItem>? MockHeroes
    {
        get => (IReadOnlyList<HomeHeroItem>?)GetValue(MockHeroesProperty);
        set => SetValue(MockHeroesProperty, value);
    }

    internal HomeContentRows? MockContentRows
    {
        get => (HomeContentRows?)GetValue(MockContentRowsProperty);
        set => SetValue(MockContentRowsProperty, value);
    }

    /// <summary>
    /// Raised when a hero action button (Play, Trailer, Versions, More details, Favorite) is
    /// clicked, with the currently shown hero. This control holds no services: the host owns
    /// the resulting behaviour.
    /// </summary>
    public event EventHandler<HomeHeroActionEventArgs>? HeroActionRequested;

    /// <summary>
    /// Raised when a content-row card is clicked, with the clicked item. Play/FavoriteToggle
    /// remain reserved for future card affordances; only Select is raised today.
    /// </summary>
    public event EventHandler<HomeContentActionEventArgs>? ContentActionRequested;

    /// <summary>Raised when the shown hero index actually changes via <see cref="ActiveHeroIndex"/>.</summary>
    public event EventHandler<HomeHeroIndexChangedEventArgs>? HeroIndexChanged;

    private static void OnHeroesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HomeView view)
        {
            view._carousel = new HeroCarouselState(view.EffectiveHeroes.Count);
            view.ShowHeroItem(0);
        }
    }

    // No code-behind state mirrors the rows: the ItemsControls update from the DP change alone.
    private static void OnContentRowsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
    }

    private static void OnShowMockChromeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HomeView view)
        {
            view.ApplyHomeModeLayout();
            view.RefreshLowerPanels();
        }
    }

    /// <summary>
    /// Step 3B.3 real-mode recomposition (mock/preview layout is the XAML default and
    /// is fully restored when ShowMockChrome is true again):
    /// real mode hides the greeting block, drops the outer 16 DIP margin so the hero
    /// is full-bleed, and switches hero/row/card geometry to the normalized
    /// StageMetrics DIP values (1 dp = 0.6 DIP). Card sizes flow through
    /// DynamicResource entries so templates update without re-realizing items.
    /// Hero data, autoplay, favorite/profile state and navigation restoration are
    /// untouched - only presentation geometry changes here.
    /// </summary>
    private void ApplyHomeModeLayout()
    {
        if (HomeContentPanel is null || GreetingHeader is null || HeroGrid is null)
        {
            return;
        }

        var real = !ShowMockChrome;
        var sidePadding = StageMetrics.RowContentPaddingHDip;
        var rowSpacing = StageMetrics.RowSpacingDip;

        GreetingHeader.Visibility = real ? Visibility.Collapsed : Visibility.Visible;
        HomeContentPanel.Margin = real ? new Thickness(0) : new Thickness(16);
        HeroGrid.Height = real ? StageMetrics.HeroBackdropHeightDip : 470;
        HeroGrid.Margin = real ? new Thickness(0, 0, 0, rowSpacing) : new Thickness(0, 0, 0, 24);

        if (HeroCopyPanel is not null)
        {
            var heroSide = StageMetrics.HeroSidePaddingDip;
            HeroCopyPanel.Margin = real
                ? new Thickness(heroSide, 0, heroSide, heroSide)
                : new Thickness(18, 0, 18, 18);
        }

        StillCardWidthDip = real ? StageMetrics.StillWidthDip : 190d;
        StillCardHeightDip = real ? StageMetrics.StillWidthDip * 9d / 16d : 106.875d;
        PosterCardWidthDip = real ? StageMetrics.PosterWidthDip : 104d;
        PosterCardHeightDip = real ? StageMetrics.PosterWidthDip * 3d / 2d : 156d;
        Resources["HomeCardCornerRadius"] = new CornerRadius(real ? StageMetrics.StillRadiusDip : 12);
        Resources["HomeCardGapMargin"] = new Thickness(0, 0, real ? StageMetrics.CardGapDip : 10, 0);

        var headingBottom = StageMetrics.RowHeadingBottomPaddingDip;
        foreach (var panel in new[] { HomeRowKeepWatchingPanel, HomeRowFavoriteMoviesPanel, HomeRowFavoriteSeriesPanel, HomeRowContinueMoviesPanel, HomeRowContinueSeriesPanel })
        {
            if (panel is not null)
            {
                panel.Margin = new Thickness(0, 0, 0, real ? rowSpacing : 22);
            }
        }

        foreach (var heading in new[] { HomeRowKeepWatchingHeading, HomeRowFavoriteMoviesHeading, HomeRowFavoriteSeriesHeading, HomeRowContinueMoviesHeading, HomeRowContinueSeriesHeading })
        {
            if (heading is not null)
            {
                heading.Margin = real
                    ? new Thickness(sidePadding, 0, sidePadding, headingBottom)
                    : new Thickness(2, 0, 2, 10);
            }
        }

        foreach (var scroller in new[] { KeepWatchingScrollViewer, FavoriteMoviesScrollViewer, FavoriteSeriesScrollViewer, ContinueMoviesScrollViewer, ContinueSeriesScrollViewer })
        {
            if (scroller is not null)
            {
                scroller.Margin = real
                    ? new Thickness(sidePadding, 0, sidePadding, 0)
                    : new Thickness(2, 0, 2, 0);
            }
        }

        if (RowsErrorBorder is not null)
        {
            RowsErrorBorder.Margin = real
                ? new Thickness(sidePadding, 0, sidePadding, rowSpacing)
                : new Thickness(0, 0, 0, 22);
        }

        if (!real && HeroBackdropGrid is not null)
        {
            HeroBackdropGrid.Opacity = 1;
        }
    }

    // Android HomeBackdrop fade: the backdrop dissolves as the content scrolls
    // (360dp of travel). Real mode only; the mock preview keeps its static hero.
    private void OnOuterScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (ShowMockChrome || HeroBackdropGrid is null)
        {
            return;
        }

        var fadeTravel = StageMetrics.Dp(360);
        var factor = fadeTravel > 0 ? Math.Min(e.VerticalOffset / fadeTravel, 1) : 0;
        HeroBackdropGrid.Opacity = 1 - (0.7 * factor);
    }

    private static void OnActiveHeroIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not HomeView view)
        {
            return;
        }

        var normalized = view._carousel.SetIndex(view.ActiveHeroIndex);
        if (normalized != view.ActiveHeroIndex)
        {
            // Re-setting the DP re-enters this callback with the normalized value (depth 1 only).
            view.ActiveHeroIndex = normalized;
            return;
        }

        view.SyncActiveHero();
        view.RestartHeroAutoAdvance();

        // Notify hosts/tests after ActiveHero has been synced so subscribers observe the new
        // hero. The normalized re-entry above returns early, so an out-of-range set raises
        // exactly once (with the DP's previous value); an unchanged index never reaches here
        // because WPF does not fire this callback for an equal value.
        if ((int)e.OldValue != normalized)
        {
            view.HeroIndexChanged?.Invoke(
                view, new HomeHeroIndexChangedEventArgs((int)e.OldValue, normalized));
        }
    }

    private static void OnMockHeroesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HomeView view && e.NewValue is IReadOnlyList<HomeHeroItem> heroes)
        {
            // Mock injection only happens in the preview host, so it implies preview chrome.
            view.ShowMockChrome = true;
            view.Heroes = heroes;
        }
    }

    private static void OnMockContentRowsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HomeView view && e.NewValue is HomeContentRows rows)
        {
            view.ShowMockChrome = true;
            view.ContentRows = rows;
        }
    }

    private IReadOnlyList<HomeHeroItem> EffectiveHeroes => Heroes ?? Array.Empty<HomeHeroItem>();

    private Border[]? _heroPagerDots;
    private HeroCarouselState _carousel = new(0);
    private int _restoreAfterLayoutSequence;
    private System.Windows.Threading.DispatcherOperation? _pendingRestoreOperation;
    private readonly DispatcherTimer _heroAutoAdvanceTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(HeroCarouselState.IntervalMilliseconds),
    };
    private double _heroLastX;
    private bool _heroAutoAdvanceEnabled;

    public HomeView()
    {
        InitializeComponent();
        _heroPagerDots = [HeroPagerDot1, HeroPagerDot2, HeroPagerDot3];
        // LaunchedEffect(activeIndex, touching, paused, items.size) guard: tick advances only when
        // CanAutoAdvance (Count >= 2, not touching, not paused); ShowHeroItem restarts the timer.
        _heroAutoAdvanceTimer.Tick += (_, _) =>
        {
            if (_carousel.CanAutoAdvance)
            {
                ShowHeroItem(_carousel.Advance());
            }
        };
        OuterScrollViewer.ScrollChanged += OnOuterScrollChanged;
        HeroGrid.MouseDown += OnHeroMouseDown;
        HeroGrid.MouseMove += OnHeroMouseMove;
        HeroGrid.MouseUp += OnHeroMouseUp;
        HeroGrid.MouseLeave += OnHeroMouseLeave;
        HeroGrid.LostMouseCapture += OnHeroLostMouseCapture;
        // Forward plain vertical wheel events from the nested horizontal rows (see handler below).
        foreach (var row in new[] { KeepWatchingScrollViewer, FavoriteMoviesScrollViewer, FavoriteSeriesScrollViewer, ContinueMoviesScrollViewer, ContinueSeriesScrollViewer })
        {
            row.AddHandler(
                UIElement.MouseWheelEvent,
                new MouseWheelEventHandler(OnHorizontalRowMouseWheel),
                handledEventsToo: true);
        }
        Loaded += (_, _) =>
        {
            LoadArtwork();
            ShowHeroItem(_carousel.Index);
            _heroAutoAdvanceEnabled = true;
            RestartHeroAutoAdvance();
        };
        Unloaded += (_, _) => StopHeroAutoAdvance();
    }

    /// <summary>Diagnostic for tests/capture: the currently shown hero item.</summary>
    internal int HeroIndex => _carousel.Index;

    /// <summary>The hero carousel state, exposed for external (host/test) control.</summary>
    internal HeroCarouselState Carousel => _carousel;

    // Mirrors HomeScreen's `paused = trendingMenu != null || infoFor != null || menuFor != null`
    // (a sheet/menu is open). The preview has no sheets, so this is exposed as an internal flag only.
    internal bool HeroAutoAdvancePaused
    {
        get => _carousel.IsPaused;
        set
        {
            _carousel.IsPaused = value;
            if (value)
            {
                _heroAutoAdvanceTimer.Stop();
            }
            else
            {
                RestartHeroAutoAdvance();
            }
        }
    }

    /// <summary>Stops the hero auto-advance timer (host closed/unloaded cleanup).</summary>
    public void StopHeroAutoAdvance()
    {
        _heroAutoAdvanceEnabled = false;
        _heroAutoAdvanceTimer.Stop();
    }

    /// <summary>
    /// Off-screen capture hook (see AdaptiveShellCapture): loads artwork and applies the
    /// responsive layout for an explicit DIP width, without showing the host window.
    /// Preview-only; normal display uses Loaded plus the host's size forwarding as before.
    /// </summary>
    internal void PrepareForOffScreenCapture(double widthDip) => PrepareForOffScreenCapture(widthDip, 0);

    internal void PrepareForOffScreenCapture(double widthDip, int heroIndex)
    {
        LoadArtwork();
        UpdateResponsiveLayout(widthDip);
        ShowHeroItem(heroIndex);
        // The timer stays disabled in capture: _heroAutoAdvanceEnabled is false and BeginTouch
        // is never called, so no auto-advance can fire while rendering off-screen.
    }

    /// <summary>
    /// Applies the width-dependent layout for the given host-window width in DIPs
    /// (the AdaptiveShellPreviewWindow forwards its ActualWidth here, as before extraction).
    /// </summary>
    internal void UpdateResponsiveLayout(double availableWidthDip)
    {
        if (availableWidthDip <= 0)
        {
            return;
        }

        // V-04 hero actions: Trailer is the only label that shortens when space is tight;
        // Play, Versions (trailing count), info and favorite always stay visible. The label text
        // itself is produced by TrailerLabelConverter from HasTrailer + this width (see
        // ShowsFullTrailerLabelAtDip), so forwarding the width is all that is needed here.
        AvailableWidthDip = availableWidthDip;

        // V-09 content rows scroll horizontally at every width (Android LazyRow), so no card
        // column collapsing is needed here.

        // V-01: the hero spans the full content width at every breakpoint (no side column).
        // The lower detail pane only exists in the wide layout; below its breakpoint the
        // star content spans the full width instead.
        RefreshLowerPanels();
    }

    // Visibility of the mock-only lower panels: the static Live-now mock list, the preview
    // footer and the MOCK DATA chip only exist in the mock preview (ShowMockChrome); the
    // detail pane additionally requires a selected hero (ActiveHero) and the wide
    // breakpoint, and binds to that hero in the XAML. In real-data mode with no selection
    // (or below the wide breakpoint) the whole lower grid collapses, so no mock panel or
    // empty placeholder leaks into the real Home.
    private void RefreshLowerPanels()
    {
        if (LowerDetailPanel is null || LowerListPanel is null || LowerDetailColumn is null ||
            LowerMockGrid is null || MockDataChip is null || PreviewFooterText is null)
        {
            return;
        }

        var showMockChrome = ShowMockChrome;
        MockDataChip.Visibility = showMockChrome ? Visibility.Visible : Visibility.Collapsed;
        PreviewFooterText.Visibility = showMockChrome ? Visibility.Visible : Visibility.Collapsed;
        LowerListPanel.Visibility = showMockChrome ? Visibility.Visible : Visibility.Collapsed;

        // The detail pane is preview scaffolding paired with the mock list: in real-data
        // mode it would float alone without the list, so the whole lower grid stays hidden
        // there; in the mock preview it binds to the shown mock hero (see HomeView.xaml).
        var showDetailPane = showMockChrome && AvailableWidthDip >= ShowsDetailPaneAtDip && ActiveHero is not null;
        LowerDetailPanel.Visibility = showDetailPane ? Visibility.Visible : Visibility.Collapsed;
        LowerDetailColumn.Width = showDetailPane ? new GridLength(316) : HiddenColumn;
        Grid.SetColumnSpan(LowerListPanel, showDetailPane && showMockChrome ? 1 : 2);
        LowerMockGrid.Visibility = showMockChrome || showDetailPane ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnHorizontalRowMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Root cause of dead vertical scrolling over the horizontal content rows: the nested
        // horizontal-only ScrollViewer marks plain vertical wheel events as handled even
        // though it cannot scroll vertically, so the outer vertical ScrollViewer never
        // receives them while the pointer is over a card in the row.
        // Clearing Handled here (this handler also runs for already-handled events) lets the
        // event keep bubbling to the outer ScrollViewer. Shift+wheel is left handled so the
        // intentional horizontal scrolling of the nested row is preserved.
        if (Keyboard.Modifiers == ModifierKeys.Shift)
        {
            return;
        }

        e.Handled = false;
    }

    private void LoadArtwork()
    {
        // Hero and card artwork is no longer assigned here: it resolves through binding
        // (HeroBackdropConverter serves the preview's local mock:// pools synchronously, in the
        // same order/files as the former manual assignments; remote URLs load through the
        // VodArtwork attached property layered above it). The backdrop follows the shown item
        // (HomeScreen: homeChrome.backdropUrl = trendingBackdrop(shownTrending)).
        // Only the static mock LiveNow panel below is outside the presentation-model rows, so it
        // keeps its direct assignment from the same wide pool (exported local reference
        // backdrops first, then cached landscape banners), warming the pool for the converters.
        var wide = HeroBackdropConverter.WideArtwork;
        Assign(LiveArtwork1, wide, 5);
        Assign(LiveArtwork2, wide, 6);
        Assign(LiveArtwork3, wide, 7);
    }

    private void ShowHeroItem(int index)
    {
        _carousel.SetIndex(index);
        // Setting ActiveHeroIndex drives the Heroes[ActiveHeroIndex] bindings (hero copy and
        // backdrop artwork load through binding, never by manual element assignment) and, via
        // OnActiveHeroIndexChanged, the pager dots. When the index is unchanged the callback
        // does not fire, so the dots are refreshed directly.
        if (ActiveHeroIndex != _carousel.Index)
        {
            ActiveHeroIndex = _carousel.Index;
        }
        else
        {
            SyncActiveHero();
        }

        // Explicit restart on every index change = LaunchedEffect(activeIndex) semantics: a
        // manual swipe also resets the full 10s interval.
        RestartHeroAutoAdvance();
    }

    // ActiveHero = Heroes[ActiveHeroIndex] (null when the collection is empty). Every hero
    // binding (copy DataContext, backdrop layers, empty-state trigger) hangs off this DP, so
    // index/collection changes update the whole hero through binding alone.
    private void SyncActiveHero()
    {
        var heroes = EffectiveHeroes;
        ActiveHero = heroes.Count == 0 ? null : heroes[_carousel.Index];
        UpdatePagerDots();
        RefreshLowerPanels();
        UpdateHeroGridVisibility();
    }

    private static void OnHeroLoadingStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HomeView view)
        {
            view.UpdateHeroGridVisibility();
        }
    }

    // Android parity (HomeScreen hasContent): a row with nothing in it is not drawn at
    // all. The hero grid collapses when there are no heroes and loading has finished,
    // instead of reserving its full height for the empty-state text. While loading it
    // stays visible so the existing loading text remains shown.
    private void UpdateHeroGridVisibility()
    {
        if (HeroGrid is null)
        {
            return;
        }

        HeroGrid.Visibility = EffectiveHeroes.Count > 0 || HeroLoadingState == HomeLoadingState.Loading
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdatePagerDots()
    {
        if (_heroPagerDots is null)
        {
            return;
        }

        // PagerDots (TrendingHero.kt): 22dp active / 12dp inactive, 4dp tall, radius 2dp,
        // spacing 5dp; active = accent, inactive = ink alpha 0.22. There is no InkBrush resource,
        // so TextBrush (#F1F5F3 dark) at opacity 0.22 is the closest theme-aware equivalent.
        // Dots beyond the item count are collapsed (the mock preview always supplies three).
        var accent = TryFindResource("AccentBrush") as System.Windows.Media.Brush;
        var inactive = TryFindResource("TextBrush") as System.Windows.Media.Brush;
        var count = EffectiveHeroes.Count;
        for (var i = 0; i < _heroPagerDots.Length; i++)
        {
            var dot = _heroPagerDots[i];
            dot.Visibility = i < count ? Visibility.Visible : Visibility.Collapsed;
            var active = i == _carousel.Index;
            dot.Width = active ? 22 : 12;
            dot.Opacity = active ? 1 : 0.22;
            if ((active ? accent : inactive) is { } brush)
            {
                dot.Background = brush;
            }
        }
    }

    private void RestartHeroAutoAdvance()
    {
        _heroAutoAdvanceTimer.Stop();
        if (_heroAutoAdvanceEnabled && _carousel.CanAutoAdvance)
        {
            _heroAutoAdvanceTimer.Start();
        }
    }

    private void OnHeroMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            // Android: `touching` is any pointer down while pressed, nothing consumed so
            // buttons still work — therefore Handled is deliberately not set here.
            _carousel.BeginTouch();
            _heroLastX = e.GetPosition(HeroGrid).X;
            _heroAutoAdvanceTimer.Stop();
        }
    }

    private void OnHeroMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_carousel.IsTouching || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        // Android detectHorizontalDragGestures accumulates the total horizontal drag; the
        // single step is applied only on drag end (see OnHeroMouseUp), never during the move.
        var x = e.GetPosition(HeroGrid).X;
        _carousel.AddDragDelta(x - _heroLastX);
        _heroLastX = x;
    }

    private void OnHeroMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            if (_carousel.EndTouch())
            {
                ShowHeroItem(_carousel.Index);
            }
            else
            {
                RestartHeroAutoAdvance();
            }
        }
    }

    // A drag released outside the hero never raises MouseUp over HeroGrid, and a lost mouse
    // capture likewise skips it: without this cleanup `touching` would stay set forever and
    // the auto-advance timer would never restart. The IsTouching guard makes this a no-op
    // when MouseUp (or an earlier leave/capture-loss) already ended the touch.
    private void OnHeroMouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => EndHeroTouchFromOutside();

    private void OnHeroLostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e) => EndHeroTouchFromOutside();

    private void EndHeroTouchFromOutside()
    {
        if (!_carousel.IsTouching)
        {
            return;
        }

        if (_carousel.EndTouch())
        {
            ShowHeroItem(_carousel.Index);
        }
        else
        {
            RestartHeroAutoAdvance();
        }
    }

    private void OnHeroPlayClicked(object sender, RoutedEventArgs e) =>
        RaiseHeroAction(HeroAction.Play);

    private void OnHeroTrailerClicked(object sender, RoutedEventArgs e) =>
        RaiseHeroAction(HeroAction.Trailer);

    private void OnHeroVersionsClicked(object sender, RoutedEventArgs e) =>
        RaiseHeroAction(HeroAction.Versions);

    private void OnHeroDetailsClicked(object sender, RoutedEventArgs e) =>
        RaiseHeroAction(HeroAction.Details);

    private void OnHeroFavoriteClicked(object sender, RoutedEventArgs e) =>
        RaiseHeroAction(HeroAction.FavoriteToggle);

    // Internal seam (same pattern as ActiveHero/HeroIndex): hosts/tests can raise an action
    // without synthesizing a click. A no-op when there is no active hero.
    internal void RaiseHeroAction(HeroAction action)
    {
        if (ActiveHero is { } hero)
        {
            HeroActionRequested?.Invoke(this, new HomeHeroActionEventArgs(hero, action));
        }
    }

    // Card templates tag their outer StackPanel with the bound item and route its
    // MouseLeftButtonUp here; untagged senders (or a non-item Tag) raise nothing.
    private void OnContentItemClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: HomeContentItem item })
        {
            RaiseContentAction(item, ContentAction.Select);
        }
    }

    // Keyboard activation for focusable card roots: Enter/Space select the card exactly
    // like a mouse click; other keys keep their default behavior (scrolling etc.).
    private void OnContentItemKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if ((e.Key == Key.Return || e.Key == Key.Space) &&
            sender is FrameworkElement { Tag: HomeContentItem item })
        {
            RaiseContentAction(item, ContentAction.Select);
            e.Handled = true;
        }
    }

    // Context-menu actions (desktop equivalent of the Android card long-press menu):
    // Play and FavoriteToggle are already handled by the real adaptive host
    // (MainWindow), Select matches click/Enter. The menu's DataContext is the
    // clicked card's item, inherited from its PlacementTarget when the menu opens;
    // the PlacementTarget Tag is the fallback resolution path.
    private void OnContentItemPlayClicked(object sender, RoutedEventArgs e) =>
        RaiseContextMenuAction(sender, ContentAction.Play);

    private void OnContentItemFavoriteClicked(object sender, RoutedEventArgs e) =>
        RaiseContextMenuAction(sender, ContentAction.FavoriteToggle);

    private void OnContentItemOpenClicked(object sender, RoutedEventArgs e) =>
        RaiseContextMenuAction(sender, ContentAction.Select);

    private void RaiseContextMenuAction(object sender, ContentAction action)
    {
        var item = (sender as FrameworkElement)?.DataContext as HomeContentItem;
        if (item is null && sender is System.Windows.Controls.MenuItem menuItem
            && menuItem.Parent is System.Windows.Controls.ContextMenu menu
            && menu.PlacementTarget is FrameworkElement { Tag: HomeContentItem tagged })
        {
            item = tagged;
        }

        RaiseContentAction(item, action);
    }

    // Internal seam for hosts/tests; a no-op for a null item.
    internal void RaiseContentAction(HomeContentItem? item, ContentAction action)
    {
        if (item is not null)
        {
            ContentActionRequested?.Invoke(this, new HomeContentActionEventArgs(item, action));
        }
    }

    private static void Assign(Image image, IReadOnlyList<BitmapImage> images, int index)
    {
        if (index < images.Count)
        {
            image.Source = images[index];
        }
    }

    /// <summary>
    /// Captures the current navigation state (outer/row scroll offsets, hero index and focused
    /// card) so the host can restore the exact viewport after a data reload (e.g. the refresh
    /// that follows a favorite toggle).
    /// </summary>
    internal HomeNavigationState CaptureNavigationState()
    {
        double outerV = OuterScrollViewer?.VerticalOffset ?? 0;
        double kwH = KeepWatchingScrollViewer?.HorizontalOffset ?? 0;
        double fmH = FavoriteMoviesScrollViewer?.HorizontalOffset ?? 0;
        double fsH = FavoriteSeriesScrollViewer?.HorizontalOffset ?? 0;
        double cmH = ContinueMoviesScrollViewer?.HorizontalOffset ?? 0;
        double csH = ContinueSeriesScrollViewer?.HorizontalOffset ?? 0;

        // Keyboard.FocusedElement is authoritative here: GetFocusedElement(this) only
        // reflects this view's own focus scope and can be null while a descendant
        // (hero button/card) holds the actual keyboard focus in the window scope.
        var focused = Keyboard.FocusedElement is FrameworkElement focusedElement &&
                      IsAncestorOf(this, focusedElement)
            ? focusedElement
            : null;
        string? vodKey = null;
        bool onHero = false;
        string? focusedHeroAction = null;
        string? focusedContentSection = null;

        if (focused is FrameworkElement fe)
        {
            if (fe.Tag is string actionTag && IsHeroActionTag(actionTag) && IsAncestorOf(HeroGrid, fe))
            {
                // Supported hero target: a named action button of the currently active hero.
                focusedHeroAction = actionTag;
                vodKey = ActiveHero?.ItemKey.Value;
                onHero = true;
            }
            else if (fe.Tag is HomeHeroItem hero)
            {
                vodKey = hero.ItemKey.Value;
                onHero = true;
            }
            else if (fe.Tag is HomeContentItem content)
            {
                vodKey = content.ItemKey.Value;
                focusedContentSection = ContentSectionOf(fe);
            }
            else
            {
                onHero = IsAncestorOf(HeroGrid, fe);
            }
        }

        return new HomeNavigationState(
            outerV, kwH, fmH, fsH, cmH, csH, ActiveHeroIndex, vodKey, onHero,
            ActiveHero?.ItemKey.Value, focusedHeroAction, focusedContentSection);
    }

    /// <summary>
    /// Restores a captured navigation state. This method is the single owner of Hero index
    /// selection, with deterministic precedence: (1) the captured <see cref="HomeNavigationState.HeroVodKey"/>
    /// when present in the current collection (first match wins), (2) the captured numeric
    /// index clamped to the collection bounds, (3) zero. Then re-applies scroll offsets and
    /// returns keyboard focus to the previously focused item when it still exists.
    /// </summary>
    internal void RestoreNavigationState(HomeNavigationState state) =>
        RestoreNavigationStateCore(state, restoreFocus: true);

    /// <summary>
    /// Schedules layout-aware restoration at <see cref="DispatcherPriority.Loaded"/> and forces
    /// a layout pass before reading scroll extents (Loaded alone does not guarantee valid
    /// ScrollableWidth/Height). The snapshot is captured locally; at execution the optional
    /// validators re-check generation/profile/home-active ownership and, separately, focus
    /// permission. Scheduling again supersedes (aborts) the previously queued restoration on
    /// this view, so at most one deferred restoration is ever pending here.
    /// </summary>
    internal void RestoreNavigationStateAfterLayout(
        HomeNavigationState state,
        Func<bool>? canRestore = null,
        Func<bool>? canRestoreFocus = null)
    {
        var sequence = Interlocked.Increment(ref _restoreAfterLayoutSequence);
        _pendingRestoreOperation?.Abort();
        var view = this;
        _pendingRestoreOperation = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (Volatile.Read(ref _restoreAfterLayoutSequence) != sequence)
            {
                return; // Superseded by a newer scheduled restoration on this view.
            }

            _pendingRestoreOperation = null;
            if (!view.IsVisible || (canRestore is not null && !canRestore()))
            {
                return;
            }

            view.UpdateLayout();
            var focusAllowed = (canRestoreFocus?.Invoke() ?? true) && view.IsWindowActiveForFocus();
            view.RestoreNavigationStateCore(state, focusAllowed);
        });
    }

    private bool IsWindowActiveForFocus()
    {
        var window = Window.GetWindow(this);
        return window is null || (window.IsActive && window.WindowState != WindowState.Minimized);
    }

    private void RestoreNavigationStateCore(HomeNavigationState state, bool restoreFocus)
    {
        // 1. Restore carousel index by VodKey precedence, then numeric fallback.
        var heroes = EffectiveHeroes;
        var targetIndex = 0;
        if (heroes.Count > 0)
        {
            var heroKeyIndex = -1;
            if (!string.IsNullOrEmpty(state.HeroVodKey))
            {
                for (var i = 0; i < heroes.Count; i++)
                {
                    if (string.Equals(heroes[i].ItemKey.Value, state.HeroVodKey, StringComparison.Ordinal))
                    {
                        heroKeyIndex = i;
                        break;
                    }
                }
            }

            targetIndex = heroKeyIndex >= 0
                ? heroKeyIndex
                : Math.Clamp(state.ActiveHeroIndex, 0, heroes.Count - 1);
        }

        ShowHeroItem(targetIndex);

        // 2. Restore the outer vertical scroll offset, clamped to the current extent.
        if (OuterScrollViewer is not null)
        {
            OuterScrollViewer.ScrollToVerticalOffset(
                Math.Clamp(state.OuterVerticalOffset, 0, OuterScrollViewer.ScrollableHeight));
        }

        // 3. Restore horizontal scroll offsets (only for rows that are actually visible;
        // collapsed/disappeared rows keep their normal initial position and no delayed
        // restoration is retained for them).
        if (KeepWatchingScrollViewer is not null && KeepWatchingScrollViewer.IsVisible)
            KeepWatchingScrollViewer.ScrollToHorizontalOffset(Math.Clamp(state.KeepWatchingHorizontalOffset, 0, KeepWatchingScrollViewer.ScrollableWidth));
        if (FavoriteMoviesScrollViewer is not null && FavoriteMoviesScrollViewer.IsVisible)
            FavoriteMoviesScrollViewer.ScrollToHorizontalOffset(Math.Clamp(state.FavoriteMoviesHorizontalOffset, 0, FavoriteMoviesScrollViewer.ScrollableWidth));
        if (FavoriteSeriesScrollViewer is not null && FavoriteSeriesScrollViewer.IsVisible)
            FavoriteSeriesScrollViewer.ScrollToHorizontalOffset(Math.Clamp(state.FavoriteSeriesHorizontalOffset, 0, FavoriteSeriesScrollViewer.ScrollableWidth));
        if (ContinueMoviesScrollViewer is not null && ContinueMoviesScrollViewer.IsVisible)
            ContinueMoviesScrollViewer.ScrollToHorizontalOffset(Math.Clamp(state.ContinueMoviesHorizontalOffset, 0, ContinueMoviesScrollViewer.ScrollableWidth));
        if (ContinueSeriesScrollViewer is not null && ContinueSeriesScrollViewer.IsVisible)
            ContinueSeriesScrollViewer.ScrollToHorizontalOffset(Math.Clamp(state.ContinueSeriesHorizontalOffset, 0, ContinueSeriesScrollViewer.ScrollableWidth));

        // 4. Restore focus when permitted (deferred path revalidates window/home activity
        // separately from scroll permission) and the captured item still exists.
        if (restoreFocus)
        {
            RestoreFocus(state);
        }
    }

    private static bool IsHeroActionTag(string tag) =>
        tag is HeroActionPlay or HeroActionTrailer or HeroActionVersions or HeroActionDetails or HeroActionFavorite;

    private Button? HeroActionButton(string action) => action switch
    {
        HeroActionPlay => HeroPlayButton,
        HeroActionTrailer => HeroTrailerButton,
        HeroActionVersions => HeroVersionsButton,
        HeroActionDetails => HeroDetailsButton,
        HeroActionFavorite => HeroFavoriteButton,
        _ => null,
    };

    private string? ContentSectionOf(DependencyObject element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, KeepWatchingScrollViewer)) return ContentSectionKeepWatching;
            if (ReferenceEquals(current, FavoriteMoviesScrollViewer)) return ContentSectionFavoriteMovies;
            if (ReferenceEquals(current, FavoriteSeriesScrollViewer)) return ContentSectionFavoriteSeries;
            if (ReferenceEquals(current, ContinueMoviesScrollViewer)) return ContentSectionContinueMovies;
            if (ReferenceEquals(current, ContinueSeriesScrollViewer)) return ContentSectionContinueSeries;
        }

        return null;
    }

    private ScrollViewer? ContentSectionViewer(string? section) => section switch
    {
        ContentSectionKeepWatching => KeepWatchingScrollViewer,
        ContentSectionFavoriteMovies => FavoriteMoviesScrollViewer,
        ContentSectionFavoriteSeries => FavoriteSeriesScrollViewer,
        ContentSectionContinueMovies => ContinueMoviesScrollViewer,
        ContentSectionContinueSeries => ContinueSeriesScrollViewer,
        _ => null,
    };

    /// <summary>
    /// Restores focus only to a supported target: the same hero action of the same hero
    /// (identity checked after Step 5 hero selection), or the same card within the same
    /// content section. Any mismatch fails safely and leaves existing focus untouched —
    /// there is never a fallback to a different action/section/card.
    /// </summary>
    private void RestoreFocus(HomeNavigationState state)
    {
        if (string.IsNullOrEmpty(state.FocusedElementVodKey))
        {
            return;
        }

        if (state.FocusIsOnHero)
        {
            if (!string.IsNullOrEmpty(state.FocusedHeroAction))
            {
                // The action belongs to the hero that was active at capture; after hero
                // restoration ActiveHero must still be that hero, otherwise the original
                // target is gone and focus must not move to another hero's action.
                if (!string.Equals(ActiveHero?.ItemKey.Value, state.FocusedElementVodKey, StringComparison.Ordinal))
                {
                    return;
                }

                var button = HeroActionButton(state.FocusedHeroAction);
                if (button is not null && button.Focusable && button.IsEnabled && button.IsVisible)
                {
                    button.Focus();
                }

                return;
            }

            // Legacy states without an action id: buttons carrying a HomeHeroItem tag.
            var legacyButton = FindVisualChildren<Button>(HeroGrid)
                .FirstOrDefault(b => b.Tag is HomeHeroItem h &&
                                     string.Equals(h.ItemKey.Value, state.FocusedElementVodKey, StringComparison.Ordinal) &&
                                     b.Focusable && b.IsVisible);
            legacyButton?.Focus();
            return;
        }

        if (!string.IsNullOrEmpty(state.FocusedContentSection))
        {
            var viewer = ContentSectionViewer(state.FocusedContentSection);
            if (viewer is null || !viewer.IsVisible)
            {
                return; // Unknown/collapsed section: never redirect to another section.
            }

            var card = FindVisualChildren<FrameworkElement>(viewer)
                .FirstOrDefault(fe => fe.Tag is HomeContentItem c &&
                                      string.Equals(c.ItemKey.Value, state.FocusedElementVodKey, StringComparison.Ordinal) &&
                                      fe.Focusable && fe.IsVisible);
            card?.Focus();
            return;
        }

        // Legacy states without a section id: previous global search behavior.
        var legacyCard = FindVisualChildren<FrameworkElement>(this)
            .FirstOrDefault(fe => fe.Tag is HomeContentItem c &&
                                  string.Equals(c.ItemKey.Value, state.FocusedElementVodKey, StringComparison.Ordinal) &&
                                  fe.Focusable && fe.IsVisible);
        legacyCard?.Focus();
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent == null) yield break;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t) yield return t;
            foreach (var descendant in FindVisualChildren<T>(child)) yield return descendant;
        }
    }

    private static bool IsAncestorOf(DependencyObject ancestor, DependencyObject descendant)
    {
        var current = descendant;
        while (current != null)
        {
            if (current == ancestor) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }
}

/// <summary>Arguments for <see cref="HomeView.HeroActionRequested"/>: the shown hero and the requested action.</summary>
public sealed record HomeHeroActionEventArgs(HomeHeroItem Hero, HeroAction Action);

/// <summary>Hero action-button actions exposed by <see cref="HomeView"/>.</summary>
public enum HeroAction
{
    Play,
    Trailer,
    Versions,
    Details,
    FavoriteToggle,
}

/// <summary>Arguments for <see cref="HomeView.ContentActionRequested"/>: the clicked item and the action.</summary>
public sealed record HomeContentActionEventArgs(HomeContentItem Item, ContentAction Action);

/// <summary>Content-row card actions exposed by <see cref="HomeView"/>: Select (click/Enter/menu Open), Play and FavoriteToggle (card context menu).</summary>
public enum ContentAction
{
    Select,
    Play,
    FavoriteToggle,
}

/// <summary>Arguments for <see cref="HomeView.HeroIndexChanged"/>: the previous and new normalized indices.</summary>
public sealed record HomeHeroIndexChangedEventArgs(int PreviousIndex, int NewIndex);

/// <summary>
/// Immutable snapshot of the Home navigation viewport (outer/row scroll offsets, hero index
/// and focused item) captured before a data reload and re-applied after it.
/// </summary>
internal sealed record HomeNavigationState(
    double OuterVerticalOffset,
    double KeepWatchingHorizontalOffset,
    double FavoriteMoviesHorizontalOffset,
    double FavoriteSeriesHorizontalOffset,
    double ContinueMoviesHorizontalOffset,
    double ContinueSeriesHorizontalOffset,
    int ActiveHeroIndex,
    string? FocusedElementVodKey,
    bool FocusIsOnHero,
    // Canonical VodKey.Value of the active hero at capture time; null when no hero was
    // active. RestoreNavigationState gives it precedence over the numeric index.
    string? HeroVodKey = null,
    // Step 7 focus identity: hero action Tag ("Play"/"Trailer"/"Versions"/"Details"/
    // "Favorite") when focus was on a hero action button, else null.
    string? FocusedHeroAction = null,
    // Step 7 focus identity: content section id (KeepWatching/FavoriteMovies/
    // FavoriteSeries/ContinueMovies/ContinueSeries) when focus was on a content card.
    string? FocusedContentSection = null);

/// <summary>
/// Pure, WPF-free Trending Hero carousel state mirroring Android TrendingHero.kt:
/// a 10s LaunchedEffect timer that restarts on index/touching/paused change, and a horizontal
/// drag that accumulates its total delta and applies exactly one step on release when the
/// accumulated magnitude is strictly greater than the swipe slop.
/// </summary>
internal sealed class HeroCarouselState
{
    /// <summary>TrendingHero.kt INTERVAL_MS: the auto-advance interval.</summary>
    public const int IntervalMilliseconds = 10_000;

    // TrendingHero.kt SWIPE_SLOP_PX = 60 physical px. At the tablet's density 2.0 (320dpi)
    // that is 30dp; the preview maps a 1280dp viewport to 1280 DIPs (1dp = 1 DIP), so the
    // equivalent WPF slop is 30 DIPs.
    public const double SwipeSlopDip = 30;

    public HeroCarouselState(int count)
    {
        Count = Math.Max(0, count);
    }

    public int Count { get; }

    public int Index { get; private set; }

    /// <summary>True while the hero is pressed (Android `touching`).</summary>
    public bool IsTouching { get; private set; }

    /// <summary>Mirrors the HomeScreen `paused` parameter (sheet/menu open) gating the timer.</summary>
    public bool IsPaused { get; set; }

    /// <summary>Total accumulated horizontal drag for the current touch, in DIPs.</summary>
    public double DraggedDip { get; private set; }

    /// <summary>Mirrors the LaunchedEffect guard: touching || paused || items.size &lt; 2 returns.</summary>
    public bool CanAutoAdvance => Count >= 2 && !IsTouching && !IsPaused;

    public int SetIndex(int index)
    {
        Index = Count == 0 ? 0 : ((index % Count) + Count) % Count;
        return Index;
    }

    public int Advance() => SetIndex(Index + 1);

    public int Step(int direction) => SetIndex(Index + direction);

    public void BeginTouch()
    {
        IsTouching = true;
        DraggedDip = 0;
    }

    public void AddDragDelta(double dxDip)
    {
        DraggedDip += dxDip;
    }

    /// <summary>
    /// Ends the touch: applies exactly one step when the accumulated drag is strictly beyond
    /// the slop (drag left advances, drag right goes back), then clears the drag state.
    /// Returns true when the index changed.
    /// </summary>
    public bool EndTouch()
    {
        var changed = Count >= 2 && Math.Abs(DraggedDip) > SwipeSlopDip;
        if (changed)
        {
            Step(DraggedDip < 0 ? 1 : -1);
        }

        DraggedDip = 0;
        IsTouching = false;
        return changed;
    }
}

/// <summary>
/// Hero Trailer button label (V-04): "Watch trailer" for a title with a trailer, shortening to
/// "Trailer" below <see cref="HomeView.ShowsFullTrailerLabelAtDip"/> DIP host width and whenever
/// there is no trailer. Usable as a single-value converter (HasTrailer) or a MultiBinding with
/// (HasTrailer, AvailableWidthDip); an unknown width (0, before the host forwards it) keeps the
/// full label, matching the preview's previous static default.
/// </summary>
internal sealed class TrailerLabelConverter : IValueConverter, IMultiValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        Label(value is true, null);

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        Label(values.Length > 0 && values[0] is true, values.Length > 1 ? values[1] as double? : null);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static string Label(bool hasTrailer, double? widthDip) =>
        hasTrailer && (widthDip is null or <= 0 or >= HomeView.ShowsFullTrailerLabelAtDip)
            ? "Watch trailer"
            : "Trailer";
}

/// <summary>
/// Watch-progress fill width: item progress (0-100) scaled to the card width passed as the
/// converter parameter (e.g. "190" for a still card, "104" for a poster card).
/// </summary>
internal sealed class ProgressWidthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var progress = value is double d ? d : 0d;
        // Parameter arrives as a literal ("190") in the mock defaults or as a
        // DynamicResource double in real mode (Step 3B.3 normalized card widths).
        var width = parameter switch
        {
            double numeric => numeric,
            string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var w) => w,
            _ => 0d,
        };
        return Math.Clamp(progress, 0d, 100d) / 100d * width;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Watch-progress fill width from (progress, card width) bindings: the width comes
/// from the HomeView card-size DPs, so real mode (normalized widths) and mock mode
/// (approved sizes) both scale the fill correctly. A Binding ConverterParameter
/// cannot carry a DynamicResource, hence the MultiBinding.
/// </summary>
internal sealed class ProgressWidthMultiConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var progress = values.Length > 0 && values[0] is double p ? p : 0d;
        var width = values.Length > 1 && values[1] is double w ? w : 0d;
        return Math.Clamp(progress, 0d, 100d) / 100d * width;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Resolves preview-local artwork tokens ("mock://wide/&lt;index&gt;", "mock://tall/&lt;index&gt;")
/// to the read-only local pools of <see cref="AdaptiveShellPreviewArtwork"/> (wide backdrops
/// preferred at 1280px decode, tall posters at 320px), loaded once and in the same order the
/// preview previously assigned them manually. Any other URL returns null: remote hero backdrops
/// (full resolution, no decode width) and card artwork load asynchronously through the
/// <see cref="VodArtwork"/> attached property layered above this converter's image — a synchronous
/// IValueConverter cannot await <see cref="HeroImageLoader"/> and refresh the binding afterwards.
/// </summary>
internal sealed class HeroBackdropConverter : IValueConverter
{
    private const string WidePrefix = "mock://wide/";
    private const string TallPrefix = "mock://tall/";

    private static readonly Lazy<IReadOnlyList<BitmapImage>> Wide =
        new(() => AdaptiveShellPreviewArtwork.LoadWide(8, 1280));

    private static readonly Lazy<IReadOnlyList<BitmapImage>> Tall =
        new(() => AdaptiveShellPreviewArtwork.LoadTall(7, 320));

    /// <summary>The wide preview pool (also used directly by the mock LiveNow panel).</summary>
    internal static IReadOnlyList<BitmapImage> WideArtwork => Wide.Value;

    /// <summary>The tall preview pool.</summary>
    internal static IReadOnlyList<BitmapImage> TallArtwork => Tall.Value;

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string url || string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (url.StartsWith(WidePrefix, StringComparison.Ordinal) &&
            int.TryParse(url[WidePrefix.Length..], out var wideIndex) &&
            wideIndex >= 0 && wideIndex < Wide.Value.Count)
        {
            return Wide.Value[wideIndex];
        }

        if (url.StartsWith(TallPrefix, StringComparison.Ordinal) &&
            int.TryParse(url[TallPrefix.Length..], out var tallIndex) &&
            tallIndex >= 0 && tallIndex < Tall.Value.Count)
        {
            return Tall.Value[tallIndex];
        }

        return null;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Passes remote artwork URLs through to the <see cref="VodArtwork"/> attached property. Preview
/// "mock://" tokens return null so VodArtwork never attempts a network fetch for local artwork
/// (the HeroBackdropConverter layer underneath already shows it).
/// </summary>
internal sealed class RemoteArtworkUrlConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string url && !url.StartsWith("mock://", StringComparison.Ordinal) ? url : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Non-empty string to Visible (used for the hero rating/logo slots and the rows error banner);
/// pass ConverterParameter="Invert" for the inverse (title text fallback when no logo exists).
/// </summary>
internal sealed class StringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var visible = value is string text && !string.IsNullOrWhiteSpace(text);
        if (parameter is string p && string.Equals(p, "Invert", StringComparison.OrdinalIgnoreCase))
        {
            visible = !visible;
        }

        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Boolean to Visibility for card decorations (rating chip, progress fill); pass
/// ConverterParameter="Invert" for the inverse (e.g. the outlined heart while not favorite).
/// </summary>
internal sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var visible = value is true;
        if (parameter is string p && string.Equals(p, "Invert", StringComparison.OrdinalIgnoreCase))
        {
            visible = !visible;
        }

        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Favorite flag to card context-menu header: the starred state names the opposite
/// action, matching the Android card menu's add/remove favorite item.
/// </summary>
internal sealed class FavoriteMenuHeaderConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? "Remove from favorites" : "Add to favorites";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Visibility for the favorite paths on rated posters. Inputs: Favorite, HasRating,
/// poster width DIP (HomeView.PosterCardWidthDip). Android omits the right mark when
/// rating chip + mark would touch (StageMedia layout rule); at the normalized real
/// poster width (62.4 DIP) the chip and heart overlap, while at mock width (104 DIP)
/// they fit. ConverterParameter="Invert" selects the outline (not-favorite) path.
/// </summary>
internal sealed class FavoriteIndicatorVisibilityConverter : IMultiValueConverter
{
    // Between real width (62.4 DIP, collides) and mock width (104 DIP, fits).
    private const double CrowdedBelowDip = 90;

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var favorite = values.Length > 0 && values[0] is true;
        var hasRating = values.Length > 1 && values[1] is true;
        var width = values.Length > 2 && values[2] is double w ? w : 104d;
        var crowded = hasRating && width < CrowdedBelowDip;

        var visible = parameter is string p && string.Equals(p, "Invert", StringComparison.OrdinalIgnoreCase)
            ? !favorite && !crowded
            : favorite && !crowded;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
