using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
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
    // Provisional content breakpoints, in WPF DIPs (not physical pixels). Tune after manual
    // checks at 900x600, 1280x720, 1600x900, 1920x1080 and 100/125/150% scaling.
    // The rail itself is fixed (Android tablet StageRail has no compact mode), so only the
    // card grid and the wide-only detail pane react to the available width.
    private const double ShowsThirdCardColumnAtDip = 1100;
    private const double ShowsDetailPaneAtDip = 1440;

    private static readonly GridLength HiddenColumn = new(0, GridUnitType.Star);

    // Hero backdrop/poster comparison (preview-only toggle). Null when no local artwork exists.
    private BitmapImage? _heroBackdrop;
    private BitmapImage? _heroPoster;
    private bool _heroPosterMode;

    public AdaptiveShellPreviewWindow()
    {
        InitializeComponent();
        // Forward plain vertical wheel events from the nested horizontal row (see handler below).
        ContinueWatchingScrollViewer.AddHandler(
            UIElement.MouseWheelEvent,
            new MouseWheelEventHandler(OnContinueWatchingMouseWheel),
            handledEventsToo: true);
        Loaded += (_, _) =>
        {
            LoadArtwork();
            UpdateResponsiveLayout(ActualWidth);
        };
        SizeChanged += (_, _) => UpdateResponsiveLayout(ActualWidth);
    }

    /// <summary>
    /// Off-screen capture hook (see AdaptiveShellCapture): loads artwork and applies the
    /// responsive layout for an explicit DIP width, without showing the window. Preview-only;
    /// normal display uses Loaded and SizeChanged as before.
    /// </summary>
    internal void PrepareForOffScreenCapture(double widthDip)
    {
        LoadArtwork();
        UpdateResponsiveLayout(widthDip);
    }

    private void OnContinueWatchingMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Root cause of dead vertical scrolling over the Continue Watching row: the nested
        // horizontal-only ScrollViewer marks plain vertical wheel events as handled even
        // though it cannot scroll vertically, so the outer vertical ScrollViewer never
        // receives them while the pointer is over a card, poster or Play glyph in the row.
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
        // banners); Browse slots use cached portrait posters at their natural 2:3 ratio.
        var wide = AdaptiveShellPreviewArtwork.LoadWide(8, 1280);
        _heroBackdrop = wide.Count > 0 ? wide[0] : null;
        Assign(HeroArtworkImage, wide, 0);
        Assign(ContinueArtwork1, wide, 1);
        Assign(ContinueArtwork2, wide, 2);
        Assign(ContinueArtwork3, wide, 3);
        Assign(ContinueArtwork4, wide, 4);
        Assign(LiveArtwork1, wide, 5);
        Assign(LiveArtwork2, wide, 6);
        Assign(LiveArtwork3, wide, 7);

        var tall = AdaptiveShellPreviewArtwork.LoadTall(7, 320);
        _heroPoster = tall.Count > 0 ? tall[0] : null;
        Assign(PosterArtwork1, tall, 1);
        Assign(PosterArtwork2, tall, 2);
        Assign(PosterArtwork3, tall, 3);
        Assign(PosterArtwork4, tall, 4);
        Assign(PosterArtwork5, tall, 5);
        Assign(PosterArtwork6, tall, 6);
    }

    private void OnHeroModeClick(object sender, RoutedEventArgs e)
    {
        _heroPosterMode = !_heroPosterMode;
        var source = _heroPosterMode ? _heroPoster : _heroBackdrop;
        if (source is not null)
        {
            HeroArtworkImage.Source = source;
        }

        HeroModeButton.Content = _heroPosterMode ? "Backdrop view" : "Poster view";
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

        // Card grid: three star columns on wide windows, two below the breakpoint.
        var showThirdCardColumn = availableWidthDip >= ShowsThirdCardColumnAtDip;
        CardColumnThird.Width = showThirdCardColumn ? new GridLength(1, GridUnitType.Star) : HiddenColumn;
        var thirdColumnVisibility = showThirdCardColumn ? Visibility.Visible : Visibility.Collapsed;
        CardThirdTop.Visibility = thirdColumnVisibility;
        CardThirdHidden.Visibility = thirdColumnVisibility;

        // V-01: the hero spans the full content width at every breakpoint (no side column).
        // The lower detail pane only exists in the wide layout; below its breakpoint the
        // star content spans the full width instead.
        var showDetailPane = availableWidthDip >= ShowsDetailPaneAtDip;
        LowerDetailPanel.Visibility = showDetailPane ? Visibility.Visible : Visibility.Collapsed;
        LowerDetailColumn.Width = showDetailPane ? new GridLength(316) : HiddenColumn;
        Grid.SetColumnSpan(LowerListPanel, showDetailPane ? 1 : 2);
    }
}
