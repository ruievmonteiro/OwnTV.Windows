using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>Cast states shown by <see cref="TopBar"/>.</summary>
public enum CastState
{
    Disconnected,
    Connected,
    Casting
}

/// <summary>
/// Destination-aware presentation mode for the Top Bar. The host shell sets this so the
/// bar shows only the controls that make sense for the active destination:
/// <see cref="Default"/> keeps every control visible (preview / bare shell), while
/// <see cref="Home"/>, <see cref="Browse"/>, <see cref="Settings"/> and <see cref="Unavailable"/> hide
/// unsupported or irrelevant actions so no control appears functional but silently
/// does nothing.
/// </summary>
public enum TopBarContext
{
    /// <summary>Every control visible; used by previews and the bare shell.</summary>
    Default,
    /// <summary>Real adaptive Home: playlist + profile actions; no cast / notifications.</summary>
    Home,
    /// <summary>Settings: profile only; playlist / cast / notifications hidden.</summary>
    Settings,
    /// <summary>Browse destinations with a real adaptive page (Movies/Series/Downloads): playlist + profile, no cast / notifications.</summary>
    Browse,
    /// <summary>Fallback / unavailable destinations: profile only; no misleading actions.</summary>
    Unavailable,
}

/// <summary>
/// Reusable Top Bar extracted verbatim from <see cref="AdaptiveShellPreviewWindow"/>
/// (approved V-03): left header, empty centre (search lives in the rail, V-02) and the
/// right-aligned ShellCluster — playlist pill, cast tool, playlist picker, notifications
/// tool and the "More" avatar. The host shell sets the dependency properties and handles
/// the click events; this control holds no services and connects nothing itself. All
/// brushes stay DynamicResource, so runtime theme replacements keep working. The defaults
/// reproduce the approved preview render exactly ("Wicker [PT]", Disconnected, no
/// notification badge, "R" avatar, preview header text); the preview header is optional
/// mock content the host may clear via <see cref="HeaderTitle"/>/<see cref="HeaderSubtitle"/>.
/// Layout is Grid Auto/* only — no Canvas/Viewbox zoom.
/// </summary>
public partial class TopBar : UserControl
{
    /// <summary>Identifies the <see cref="PlaylistTitle"/> dependency property.</summary>
    public static readonly DependencyProperty PlaylistTitleProperty = DependencyProperty.Register(
        nameof(PlaylistTitle),
        typeof(string),
        typeof(TopBar),
        new FrameworkPropertyMetadata("Wicker [PT]", OnPlaylistTitleChanged));

    /// <summary>Identifies the <see cref="CastState"/> dependency property.</summary>
    public static readonly DependencyProperty CastStateProperty = DependencyProperty.Register(
        nameof(CastState),
        typeof(CastState),
        typeof(TopBar),
        new FrameworkPropertyMetadata(CastState.Disconnected, OnCastStateChanged));

    /// <summary>Identifies the <see cref="NotificationCount"/> dependency property.</summary>
    public static readonly DependencyProperty NotificationCountProperty = DependencyProperty.Register(
        nameof(NotificationCount),
        typeof(int),
        typeof(TopBar),
        new FrameworkPropertyMetadata(0, OnNotificationCountChanged));

    /// <summary>Identifies the <see cref="ProfileInitial"/> dependency property.</summary>
    public static readonly DependencyProperty ProfileInitialProperty = DependencyProperty.Register(
        nameof(ProfileInitial),
        typeof(string),
        typeof(TopBar),
        new FrameworkPropertyMetadata("R", OnProfileChanged));

    /// <summary>Identifies the <see cref="ProfileImageSource"/> dependency property.</summary>
    public static readonly DependencyProperty ProfileImageSourceProperty = DependencyProperty.Register(
        nameof(ProfileImageSource),
        typeof(ImageSource),
        typeof(TopBar),
        new FrameworkPropertyMetadata(null, OnProfileChanged));

    /// <summary>Identifies the <see cref="HeaderTitle"/> dependency property.</summary>
    public static readonly DependencyProperty HeaderTitleProperty = DependencyProperty.Register(
        nameof(HeaderTitle),
        typeof(string),
        typeof(TopBar),
        new FrameworkPropertyMetadata("ADAPTIVE SHELL PREVIEW", OnHeaderChanged));

    /// <summary>Identifies the <see cref="IsChromeTransparent"/> dependency property.</summary>
    public static readonly DependencyProperty IsChromeTransparentProperty = DependencyProperty.Register(
        nameof(IsChromeTransparent),
        typeof(bool),
        typeof(TopBar),
        new FrameworkPropertyMetadata(false, OnChromeTransparencyChanged));

    /// <summary>Identifies the <see cref="HeaderSubtitle"/> dependency property.</summary>
    public static readonly DependencyProperty HeaderSubtitleProperty = DependencyProperty.Register(
        nameof(HeaderSubtitle),
        typeof(string),
        typeof(TopBar),
        new FrameworkPropertyMetadata("Layout prototype · no services connected", OnHeaderChanged));

    /// <summary>Identifies the <see cref="Destination"/> dependency property.</summary>
    public static readonly DependencyProperty DestinationProperty = DependencyProperty.Register(
        nameof(Destination),
        typeof(TopBarContext),
        typeof(TopBar),
        new FrameworkPropertyMetadata(TopBarContext.Default, OnDestinationChanged));

    public TopBar()
    {
        InitializeComponent();
        UpdateHeader();
        UpdatePlaylistTitle();
        UpdateCastState();
        UpdateNotificationBadge();
        UpdateProfileAvatar();
        ApplyDestination();
    }

    /// <summary>Resume playlist name shown in the playlist pill.</summary>
    public string? PlaylistTitle
    {
        get => (string?)GetValue(PlaylistTitleProperty);
        set => SetValue(PlaylistTitleProperty, value);
    }

    /// <summary>Current cast state; Connected/Casting tint the cast glyph with the accent.</summary>
    public CastState CastState
    {
        get => (CastState)GetValue(CastStateProperty);
        set => SetValue(CastStateProperty, value);
    }

    /// <summary>Unread notification count; zero (the default) shows no badge.</summary>
    public int NotificationCount
    {
        get => (int)GetValue(NotificationCountProperty);
        set => SetValue(NotificationCountProperty, value);
    }

    /// <summary>Initial shown in the "More" avatar when no <see cref="ProfileImageSource"/> is set.</summary>
    public string? ProfileInitial
    {
        get => (string?)GetValue(ProfileInitialProperty);
        set => SetValue(ProfileInitialProperty, value);
    }

    /// <summary>Optional profile image, shown clipped to the 32 dp circular avatar when set.</summary>
    public ImageSource? ProfileImageSource
    {
        get => (ImageSource?)GetValue(ProfileImageSourceProperty);
        set => SetValue(ProfileImageSourceProperty, value);
    }

    /// <summary>
    /// Optional left header title (preview-only mock content by default). Clearing both
    /// header texts collapses the header panel.
    /// </summary>
    public string? HeaderTitle
    {
        get => (string?)GetValue(HeaderTitleProperty);
        set => SetValue(HeaderTitleProperty, value);
    }

    /// <summary>Optional left header subtitle, shown under <see cref="HeaderTitle"/>.</summary>
    public string? HeaderSubtitle
    {
        get => (string?)GetValue(HeaderSubtitleProperty);
        set => SetValue(HeaderSubtitleProperty, value);
    }

    /// <summary>
    /// Destination-aware presentation mode. Controls which Top Bar actions are visible so
    /// no control appears functional but silently does nothing. Defaults to
    /// <see cref="TopBarContext.Default"/> (every control visible), which keeps previews
    /// and the bare shell unchanged.
    /// </summary>
    public TopBarContext Destination
    {
        get => (TopBarContext)GetValue(DestinationProperty);
        set => SetValue(DestinationProperty, value);
    }

    /// <summary>
    /// When true, the bar chrome (opaque RailBrush fill and bottom border) becomes
    /// transparent so content behind the bar shows through. The host shell enables
    /// this only while its content overlays the bar (real adaptive Home, Step 3B.3);
    /// the default false keeps the approved opaque bar everywhere else.
    /// </summary>
    public bool IsChromeTransparent
    {
        get => (bool)GetValue(IsChromeTransparentProperty);
        set => SetValue(IsChromeTransparentProperty, value);
    }

    private static void OnChromeTransparencyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TopBar topBar && topBar.TopBarBorder is not null)
        {
            if ((bool)e.NewValue)
            {
                topBar.TopBarBorder.Background = System.Windows.Media.Brushes.Transparent;
                topBar.TopBarBorder.BorderThickness = new Thickness(0);
            }
            else
            {
                topBar.TopBarBorder.SetResourceReference(
                    System.Windows.Controls.Border.BackgroundProperty, "RailBrush");
                topBar.TopBarBorder.BorderThickness = new Thickness(0, 0, 0, 1);
            }
        }
    }

    /// <summary>Raised when the playlist pill is clicked; the host shell owns the result.</summary>
    public event EventHandler? PlaylistClicked;

    /// <summary>Raised when the cast tool is clicked; the host shell owns the result.</summary>
    public event EventHandler? CastClicked;

    /// <summary>Raised when the notifications tool is clicked; the host shell owns the result.</summary>
    public event EventHandler? NotificationsClicked;

    /// <summary>Raised when the "More" avatar is clicked; the host shell owns the result.</summary>
    public event EventHandler? MoreClicked;

    /// <summary>Raised when the playlist picker pill is clicked; the host shell owns the result.</summary>
    public event EventHandler? PlaylistPickerClicked;

    private static void OnPlaylistTitleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TopBar topBar)
        {
            topBar.UpdatePlaylistTitle();
        }
    }

    private static void OnCastStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TopBar topBar)
        {
            topBar.UpdateCastState();
        }
    }

    private static void OnNotificationCountChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TopBar topBar)
        {
            topBar.UpdateNotificationBadge();
        }
    }

    private static void OnProfileChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TopBar topBar)
        {
            topBar.UpdateProfileAvatar();
        }
    }

    private static void OnHeaderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TopBar topBar)
        {
            topBar.UpdateHeader();
        }
    }

    private void OnPlaylistButtonClick(object sender, RoutedEventArgs e) =>
        PlaylistClicked?.Invoke(this, EventArgs.Empty);

    private void OnCastButtonClick(object sender, RoutedEventArgs e) =>
        CastClicked?.Invoke(this, EventArgs.Empty);

    private void OnPlaylistPickerButtonClick(object sender, RoutedEventArgs e) =>
        PlaylistPickerClicked?.Invoke(this, EventArgs.Empty);

    private void OnNotificationsButtonClick(object sender, RoutedEventArgs e) =>
        NotificationsClicked?.Invoke(this, EventArgs.Empty);

    private void OnMoreButtonClick(object sender, RoutedEventArgs e) =>
        MoreClicked?.Invoke(this, EventArgs.Empty);

    private void UpdateHeader()
    {
        // Guard: the DP callback can fire before the constructor has built the named
        // elements (e.g. a binding applied during InitializeComponent).
        if (HeaderPanel is null)
        {
            return;
        }

        HeaderTitleText.Text = HeaderTitle ?? string.Empty;
        HeaderTitleText.Visibility = string.IsNullOrWhiteSpace(HeaderTitle)
            ? Visibility.Collapsed
            : Visibility.Visible;
        HeaderSubtitleText.Text = HeaderSubtitle ?? string.Empty;
        HeaderSubtitleText.Visibility = string.IsNullOrWhiteSpace(HeaderSubtitle)
            ? Visibility.Collapsed
            : Visibility.Visible;
        HeaderPanel.Visibility = string.IsNullOrWhiteSpace(HeaderTitle) &&
                                 string.IsNullOrWhiteSpace(HeaderSubtitle)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private static void OnDestinationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TopBar topBar)
        {
            topBar.ApplyDestination();
        }
    }

    /// <summary>
    /// Applies the contextual visibility for the active destination. Playlist pill and
    /// picker, cast tool and notifications tool are hidden when they are irrelevant or
    /// unsupported; the More (profile) avatar is always visible as the shell's persistent
    /// profile control.
    /// </summary>
    private void ApplyDestination()
    {
        var showPlaylist = Destination is TopBarContext.Default or TopBarContext.Home or TopBarContext.Browse;
        var showUnsupported = Destination == TopBarContext.Default;

        if (PlaylistButton is not null)
        {
            PlaylistButton.Visibility = showPlaylist ? Visibility.Visible : Visibility.Collapsed;
        }
        if (PlaylistPickerButton is not null)
        {
            PlaylistPickerButton.Visibility = showPlaylist ? Visibility.Visible : Visibility.Collapsed;
        }
        if (CastButton is not null)
        {
            CastButton.Visibility = showUnsupported ? Visibility.Visible : Visibility.Collapsed;
        }
        if (NotificationsButton is not null)
        {
            NotificationsButton.Visibility = showUnsupported ? Visibility.Visible : Visibility.Collapsed;
        }
        // MoreButton stays visible on every destination (shell profile control).
    }

    private void UpdatePlaylistTitle()
    {
        if (PlaylistTitleText is null)
        {
            return;
        }

        PlaylistTitleText.Text = PlaylistTitle ?? string.Empty;
        PlaylistTitleText.Visibility = string.IsNullOrWhiteSpace(PlaylistTitle)
            ? Visibility.Collapsed
            : Visibility.Visible;
        PlaylistButton.ToolTip = string.IsNullOrWhiteSpace(PlaylistTitle)
            ? "Playlist (mock)"
            : $"{PlaylistTitle} (mock)";
    }

    private void UpdateCastState()
    {
        if (CastButton is null)
        {
            return;
        }

        CastButton.ToolTip = CastState switch
        {
            CastState.Connected => "Cast — Connected (mock)",
            CastState.Casting => "Cast — Casting (mock)",
            _ => "Cast — Disconnected (mock)",
        };

        // SetResourceReference preserves the DynamicResource brush, so runtime theme
        // replacements keep reaching the glyph. Disconnected keeps the extracted
        // TextBrush stroke; an active cast takes the accent.
        CastIcon.SetResourceReference(
            Path.StrokeProperty,
            CastState == CastState.Disconnected ? "TextBrush" : "AccentBrush");
    }

    private void UpdateNotificationBadge()
    {
        if (NotificationBadge is null)
        {
            return;
        }

        if (NotificationCount > 0)
        {
            NotificationBadgeText.Text = NotificationCount > 99 ? "99+" : NotificationCount.ToString();
            NotificationBadge.Visibility = Visibility.Visible;
            NotificationsButton.ToolTip = $"Notifications ({NotificationCount}) (mock)";
        }
        else
        {
            NotificationBadgeText.Text = string.Empty;
            NotificationBadge.Visibility = Visibility.Collapsed;
            NotificationsButton.ToolTip = "Notifications (mock)";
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
        }
        else
        {
            // Approved default render: initial ("R") on the warm gradient (verbatim).
            ProfileImage.Source = null;
            ProfileImage.Visibility = Visibility.Collapsed;
            ProfileInitialText.Text = ProfileInitial ?? string.Empty;
            ProfileInitialText.Visibility = string.IsNullOrWhiteSpace(ProfileInitial)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
    }
}
