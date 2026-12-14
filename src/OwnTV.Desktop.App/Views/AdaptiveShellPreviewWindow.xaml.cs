using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Image = System.Windows.Controls.Image;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Isolated, opt-in adaptive-shell prototype. Mock labels and navigation only: this window
/// holds no services, subscriptions or playback, and does not navigate to production views.
/// Artwork, when shown, is read-only cached imagery under neutral mock labels (see
/// <see cref="AdaptiveShellPreviewArtwork"/>); no database or network is used.
/// Responsiveness is driven by the window's available width in DIPs (ActualWidth) using
/// Grid Auto/* sizing only — no proportional window-fraction scaling.
/// </summary>
public partial class AdaptiveShellPreviewWindow : Window
{
    // Provisional breakpoints, in WPF DIPs (not physical pixels). Tune after manual
    // checks at 900x600, 1280x720, 1600x900, 1920x1080 and 100/125/150% scaling.
    // The rail itself is fixed (Android tablet StageRail has no compact mode) and the
    // content rows scroll horizontally at every width, so only the hero Trailer label
    // (V-04: it shortens when space is tight) and the wide-only detail pane react.
    private const double ShowsFullTrailerLabelAtDip = 1100;
    private const double ShowsDetailPaneAtDip = 1440;

    private static readonly GridLength HiddenColumn = new(0, GridUnitType.Star);

    // V-04/V-15 hero pager (preview-only mock items): mirrors Android TrendingHero.kt — auto-advance
    // every 10s, paused only while the hero is pressed (touching) or a sheet/menu is open (paused);
    // hovering the hero does not pause. The backdrop follows the shown item.
    private sealed record HeroItem(string Eyebrow, string Title, string Meta, string Rating, string Synopsis);

    private static readonly HeroItem[] HeroItems =
    [
        new("#1 in Trending · Movies", "Matchday Live", "2026 · Drama · 90 min", "7.7",
            "Live coverage, studio analysis and highlights — the big match, all in one place, with experts breaking down every key moment as it happens."),
        new("#2 in Trending · Movies", "Harbour Nights", "2026 · Thriller · 1h 58m", "8.1",
            "A harbour city after dark, where old loyalties surface and a quiet investigation starts to unravel a much bigger scheme."),
        new("#3 in Trending · Movies", "Northern Signal", "2025 · Mystery · 2h 05m", "7.3",
            "A faint signal from the north draws a small crew into a mystery that none of them expected to find."),
    ];

    private readonly Border[] _heroPagerDots;
    private readonly HeroCarouselState _carousel = new(HeroItems.Length);
    private readonly List<BitmapImage> _heroBackdrops = [];
    private readonly DispatcherTimer _heroAutoAdvanceTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(HeroCarouselState.IntervalMilliseconds),
    };
    private double _heroLastX;
    private bool _heroAutoAdvanceEnabled;

    public AdaptiveShellPreviewWindow()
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
        HeroGrid.MouseDown += OnHeroMouseDown;
        HeroGrid.MouseMove += OnHeroMouseMove;
        HeroGrid.MouseUp += OnHeroMouseUp;
        HeroGrid.MouseLeave += OnHeroMouseLeave;
        HeroGrid.LostMouseCapture += OnHeroLostMouseCapture;
        // Forward plain vertical wheel events from the nested horizontal rows (see handler below).
        foreach (var row in new[] { KeepWatchingScrollViewer, FavoriteMoviesScrollViewer, FavoriteSeriesScrollViewer, ContinueMoviesScrollViewer })
        {
            row.AddHandler(
                UIElement.MouseWheelEvent,
                new MouseWheelEventHandler(OnHorizontalRowMouseWheel),
                handledEventsToo: true);
        }
        Loaded += (_, _) =>
        {
            LoadArtwork();
            UpdateResponsiveLayout(ActualWidth);
            ShowHeroItem(_carousel.Index);
            _heroAutoAdvanceEnabled = true;
            RestartHeroAutoAdvance();
        };
        Closed += (_, _) =>
        {
            _heroAutoAdvanceEnabled = false;
            _heroAutoAdvanceTimer.Stop();
        };
        SizeChanged += (_, _) => UpdateResponsiveLayout(ActualWidth);
    }

    /// <summary>Diagnostic for tests/capture: the currently shown hero item.</summary>
    internal int HeroIndex => _carousel.Index;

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

    /// <summary>
    /// Off-screen capture hook (see AdaptiveShellCapture): loads artwork and applies the
    /// responsive layout for an explicit DIP width, without showing the window. Preview-only;
    /// normal display uses Loaded and SizeChanged as before.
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
        // Wide slots prefer the exported local reference backdrops (then cached landscape
        // banners); poster slots use cached portrait posters at their natural 2:3 ratio.
        var wide = AdaptiveShellPreviewArtwork.LoadWide(8, 1280);
        // Android preloads the next item's backdrop; here every hero backdrop is already decoded
        // synchronously (OnLoad + frozen) in LoadWide, so switching is instant. The backdrop
        // follows the shown item (HomeScreen: homeChrome.backdropUrl = trendingBackdrop(shownTrending)).
        _heroBackdrops.Clear();
        for (var i = 0; i < HeroItems.Length && i < wide.Count; i++)
        {
            _heroBackdrops.Add(wide[i]);
        }

        Assign(HeroArtworkImage, wide, 0);
        Assign(KeepArtwork1, wide, 1);
        Assign(KeepArtwork2, wide, 2);
        Assign(KeepArtwork3, wide, 3);
        Assign(KeepArtwork4, wide, 4);
        Assign(LiveArtwork1, wide, 5);
        Assign(LiveArtwork2, wide, 6);
        Assign(LiveArtwork3, wide, 7);

        var tall = AdaptiveShellPreviewArtwork.LoadTall(7, 320);
        Assign(FavoriteMovieArtwork1, tall, 1);
        Assign(FavoriteSeriesArtwork1, tall, 2);
        Assign(ContinueMovieArtwork1, tall, 3);
    }

    private void ShowHeroItem(int index)
    {
        _carousel.SetIndex(index);
        var item = HeroItems[_carousel.Index];
        HeroEyebrowText.Text = item.Eyebrow;
        HeroTitleText.Text = item.Title;
        HeroMetaText.Text = item.Meta;
        HeroRatingText.Text = item.Rating;
        HeroSynopsisText.Text = item.Synopsis;

        if (_carousel.Index < _heroBackdrops.Count)
        {
            HeroArtworkImage.Source = _heroBackdrops[_carousel.Index];
        }

        // PagerDots (TrendingHero.kt): 22dp active / 12dp inactive, 4dp tall, radius 2dp,
        // spacing 5dp; active = accent, inactive = ink alpha 0.22. There is no InkBrush resource,
        // so TextBrush (#F1F5F3 dark) at opacity 0.22 is the closest theme-aware equivalent.
        var accent = TryFindResource("AccentBrush") as System.Windows.Media.Brush;
        var inactive = TryFindResource("TextBrush") as System.Windows.Media.Brush;
        for (var i = 0; i < _heroPagerDots.Length; i++)
        {
            var dot = _heroPagerDots[i];
            var active = i == _carousel.Index;
            dot.Width = active ? 22 : 12;
            dot.Opacity = active ? 1 : 0.22;
            if ((active ? accent : inactive) is { } brush)
            {
                dot.Background = brush;
            }
        }

        // Explicit restart on every index change = LaunchedEffect(activeIndex) semantics: a
        // manual swipe also resets the full 10s interval.
        RestartHeroAutoAdvance();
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

    private static void Assign(Image image, IReadOnlyList<BitmapImage> images, int index)
    {
        if (index < images.Count)
        {
            image.Source = images[index];
        }
    }

    private void UpdateResponsiveLayout(double availableWidthDip)
    {
        if (availableWidthDip <= 0)
        {
            return;
        }

        // RailColumn.Width stays fixed in XAML (70 DIP = 12 margin + 58 rail); the tablet rail
        // has no compact/labelled modes, so nothing rail-related is adjusted here.

        // V-04 hero actions: Trailer is the only label that shortens when space is tight;
        // Play, Versions (trailing count), info and favorite always stay visible.
        HeroTrailerLabel.Text = availableWidthDip >= ShowsFullTrailerLabelAtDip ? "Watch trailer" : "Trailer";

        // V-09 content rows scroll horizontally at every width (Android LazyRow), so no card
        // column collapsing is needed here.

        // V-01: the hero spans the full content width at every breakpoint (no side column).
        // The lower detail pane only exists in the wide layout; below its breakpoint the
        // star content spans the full width instead.
        var showDetailPane = availableWidthDip >= ShowsDetailPaneAtDip;
        LowerDetailPanel.Visibility = showDetailPane ? Visibility.Visible : Visibility.Collapsed;
        LowerDetailColumn.Width = showDetailPane ? new GridLength(316) : HiddenColumn;
        Grid.SetColumnSpan(LowerListPanel, showDetailPane ? 1 : 2);
    }
}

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
