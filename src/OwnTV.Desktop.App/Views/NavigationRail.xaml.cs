using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using Button = System.Windows.Controls.Button;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>Destinations shown by <see cref="NavigationRail"/>, in rail order.</summary>
public enum NavigationItem
{
    Search,
    Home,
    LiveTV,
    Sports,
    TVGuide,
    Movies,
    Series,
    Downloads,
    More
}

/// <summary>
/// Reusable Navigation Rail normalized to the Android Tablet StageRail reference
/// (Phase 3, Step 3B.5): floating glass pill with BrandMark, 9 icon-only items and
/// the profile avatar. All geometry uses StageMetrics (the single 1 dp = 0.6 DIP
/// conversion site). The host shell owns navigation: it sets <see cref="ActiveItem"/>
/// (two-way by default) and handles <see cref="NavigationRequested"/>; this control
/// holds no services and performs no navigation itself. All brushes stay DynamicResource,
/// so runtime theme replacements keep working.
///
/// Layout is ScrollViewer &gt; Border &gt; StackPanel so the rail scrolls vertically when
/// its content exceeds the available height: no clipped destinations, no custom scrolling,
/// mouse wheel and keyboard access preserved, no unnecessary visible scrollbar.
///
/// Compact mode (available height &lt; 600 dp = 360 DIP): hides BrandMark and the avatar,
/// keeps Search visible for mouse/keyboard access, reduces vertical occupation, preserves
/// all navigation access via the remaining icons. Visual geometry and interaction geometry
/// stay separate: buttons keep a <see cref="StageMetrics.MinInteractiveTargetDip"/> hit area
/// so the drawn glyph never becomes the sole clickable target.
/// </summary>
public partial class NavigationRail : UserControl
{
    /// <summary>Compact-mode threshold: Android 600 dp = 360 DIP.</summary>
    public const double CompactThresholdDip = 360;

    /// <summary>Identifies the <see cref="ActiveItem"/> dependency property.</summary>
    public static readonly DependencyProperty ActiveItemProperty = DependencyProperty.Register(
        nameof(ActiveItem),
        typeof(NavigationItem),
        typeof(NavigationRail),
        new FrameworkPropertyMetadata(
            NavigationItem.Home,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnActiveItemChanged));

    /// <summary>Identifies the <see cref="ProfileInitial"/> dependency property.</summary>
    public static readonly DependencyProperty ProfileInitialProperty = DependencyProperty.Register(
        nameof(ProfileInitial),
        typeof(string),
        typeof(NavigationRail),
        new FrameworkPropertyMetadata("R", OnProfileChanged));

    /// <summary>Identifies the <see cref="ProfileImageSource"/> dependency property.</summary>
    public static readonly DependencyProperty ProfileImageSourceProperty = DependencyProperty.Register(
        nameof(ProfileImageSource),
        typeof(ImageSource),
        typeof(NavigationRail),
        new FrameworkPropertyMetadata(null, OnProfileChanged));

    private readonly Dictionary<NavigationItem, (Button Button, Path Icon)> _items;
    private bool _isCompact;

    public NavigationRail()
    {
        InitializeComponent();
        _items = new Dictionary<NavigationItem, (Button, Path)>
        {
            [NavigationItem.Search] = (SearchButton, SearchIcon),
            [NavigationItem.Home] = (HomeButton, HomeIcon),
            [NavigationItem.LiveTV] = (LiveTvButton, LiveTvIcon),
            [NavigationItem.Sports] = (SportsButton, SportsIcon),
            [NavigationItem.TVGuide] = (TvGuideButton, TvGuideIcon),
            [NavigationItem.Movies] = (MoviesButton, MoviesIcon),
            [NavigationItem.Series] = (SeriesButton, SeriesIcon),
            [NavigationItem.Downloads] = (DownloadsButton, DownloadsIcon),
            [NavigationItem.More] = (MoreButton, MoreIcon),
        };
        UpdateActiveVisuals();
        UpdateProfileAvatar();
        ApplyCompactMode();
        SizeChanged += OnSizeChanged;
    }

    /// <summary>The currently selected destination; drives the active button style and icon stroke.</summary>
    public NavigationItem ActiveItem
    {
        get => (NavigationItem)GetValue(ActiveItemProperty);
        set => SetValue(ActiveItemProperty, value);
    }

    /// <summary>
    /// Initial shown in the profile avatar when no <see cref="ProfileImageSource"/> is set.
    /// The default "R" keeps the approved Person glyph (the extracted default render); any
    /// other non-empty value replaces the glyph with that initial.
    /// </summary>
    public string ProfileInitial
    {
        get => (string)GetValue(ProfileInitialProperty);
        set => SetValue(ProfileInitialProperty, value);
    }

    /// <summary>Optional profile image, shown clipped to the 32 dp circular avatar when set.</summary>
    public ImageSource? ProfileImageSource
    {
        get => (ImageSource?)GetValue(ProfileImageSourceProperty);
        set => SetValue(ProfileImageSourceProperty, value);
    }

    /// <summary>Raised when a rail item is clicked; the host shell owns the resulting navigation.</summary>
    public event EventHandler<NavigationItem>? NavigationRequested;

    private static void OnActiveItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NavigationRail rail)
        {
            rail.UpdateActiveVisuals();
        }
    }

    private static void OnProfileChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NavigationRail rail)
        {
            rail.UpdateProfileAvatar();
        }
    }

    private void OnNavigationButtonClick(object sender, RoutedEventArgs e)
    {
        foreach (var (item, (button, _)) in _items)
        {
            if (ReferenceEquals(button, sender))
            {
                NavigationRequested?.Invoke(this, item);
                return;
            }
        }
    }

    private void UpdateActiveVisuals()
    {
        // Guard: the DP callback can fire before the constructor has mapped the named
        // elements (e.g. a binding applied during InitializeComponent).
        if (_items is null)
        {
            return;
        }

        var activeStyle = TryFindResource("PreviewRailButtonActive") as Style;
        var inactiveStyle = TryFindResource("PreviewRailButton") as Style;
        foreach (var (item, (button, icon)) in _items)
        {
            var active = item == ActiveItem;
            if (activeStyle is not null && inactiveStyle is not null)
            {
                button.Style = active ? activeStyle : inactiveStyle;
            }

            if (active)
            {
                // SetResourceReference preserves the original DynamicResource AccentBrush,
                // so runtime theme replacements keep reaching the active icon.
                icon.SetResourceReference(Path.StrokeProperty, "AccentBrush");
            }
            else
            {
                // Clear the local/dynamic value so the PreviewRailIconPath style stroke
                // (DynamicResource MutedTextBrush) applies again.
                icon.ClearValue(Path.StrokeProperty);
            }
        }
    }

    private void UpdateProfileAvatar()
    {
        if (ProfileImage is null)
        {
            return;
        }

        if (ProfileImageSource is not null)
        {
            ProfileImage.Source = ProfileImageSource;
            ProfileImage.Visibility = Visibility.Visible;
            ProfileInitialText.Visibility = Visibility.Collapsed;
            ProfileIcon.Visibility = Visibility.Collapsed;
        }
        else if (!string.IsNullOrWhiteSpace(ProfileInitial) &&
                 !string.Equals(ProfileInitial, "R", StringComparison.Ordinal))
        {
            ProfileImage.Source = null;
            ProfileImage.Visibility = Visibility.Collapsed;
            ProfileInitialText.Text = ProfileInitial;
            ProfileInitialText.Visibility = Visibility.Visible;
            ProfileIcon.Visibility = Visibility.Collapsed;
        }
        else
        {
            // Approved default render: Person glyph on AccentSoftBrush (verbatim).
            ProfileImage.Source = null;
            ProfileImage.Visibility = Visibility.Collapsed;
            ProfileInitialText.Visibility = Visibility.Collapsed;
            ProfileIcon.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// Whether the rail is in compact mode (available height below the compact threshold).
    /// In compact mode BrandMark, Search and the avatar are hidden so navigation access
    /// is preserved in a smaller vertical footprint.
    /// </summary>
    public bool IsCompact => _isCompact;

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyCompactMode();
    }

    /// <summary>
    /// Applies compact mode based on the rail's actual rendered height (the available
    /// adaptive viewport height, not the outer native window height). When the available
    /// height drops below 600 dp = 360 DIP, BrandMark, Search and the avatar are hidden
    /// and vertical occupation is reduced; all nine navigation items remain reachable.
    /// </summary>
    private void ApplyCompactMode()
    {
        var availableHeight = ActualHeight;
        var compact = availableHeight > 0 && availableHeight < CompactThresholdDip;
        if (compact == _isCompact)
        {
            return;
        }

        _isCompact = compact;

        if (BrandMarkBorder is not null)
        {
            BrandMarkBorder.Visibility = _isCompact ? Visibility.Collapsed : Visibility.Visible;
        }
        // Search stays visible in compact mode so it remains reachable via mouse and
        // keyboard; the rail ScrollViewer makes it accessible when it does not fit in
        // the available height. No new Search implementation, no new navigation menu.
        if (SearchButton is not null)
        {
            SearchButton.Visibility = Visibility.Visible;
        }
        if (ProfileAvatarBorder is not null)
        {
            ProfileAvatarBorder.Visibility = _isCompact ? Visibility.Collapsed : Visibility.Visible;
        }

        // Reduce vertical occupation in compact mode: tighter top/bottom padding and
        // smaller item gap. The glass pill keeps its width and radius.
        if (RailPanel is not null)
        {
            RailPanel.Margin = _isCompact ? new Thickness(0, 6, 0, 6) : new Thickness(0);
        }
        var itemMargin = _isCompact ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 0, 3);
        foreach (var (_, (button, _)) in _items)
        {
            button.Margin = itemMargin;
        }
        if (BrandMarkBorder is not null)
        {
            BrandMarkBorder.Margin = _isCompact
                ? new Thickness(0, 0, 0, 4)
                : new Thickness(0, 0, 0, 14);
        }
        if (ProfileAvatarBorder is not null)
        {
            ProfileAvatarBorder.Margin = _isCompact
                ? new Thickness(0, 6, 0, 0)
                : new Thickness(0, 14, 0, 0);
        }
    }
}
