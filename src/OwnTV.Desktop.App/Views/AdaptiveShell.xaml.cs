using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Reusable adaptive shell layout for OwnTV Windows.
/// Hosts the navigation rail, top bar, and a content host.
/// All brushes are DynamicResource so UiThemeService replacements keep working.
/// Layout is Grid Auto/* only: no absolute positioning, global zoom or proportional converters.
/// </summary>
public partial class AdaptiveShell : UserControl
{
    /// <summary>Identifies the <see cref="ActiveNavigationItem"/> dependency property.</summary>
    public static readonly DependencyProperty ActiveNavigationItemProperty = DependencyProperty.Register(
        nameof(ActiveNavigationItem),
        typeof(NavigationItem),
        typeof(AdaptiveShell),
        new FrameworkPropertyMetadata(NavigationItem.Home, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnActiveNavigationItemChanged));

    /// <summary>Identifies the <see cref="IsTopBarOverlaid"/> dependency property.</summary>
    public static readonly DependencyProperty IsTopBarOverlaidProperty = DependencyProperty.Register(
        nameof(IsTopBarOverlaid),
        typeof(bool),
        typeof(AdaptiveShell),
        new FrameworkPropertyMetadata(false, OnTopBarOverlaidChanged));

    /// <summary>Identifies the <see cref="Content"/> dependency property.</summary>
    public static new readonly DependencyProperty ContentProperty = DependencyProperty.Register(
        nameof(Content),
        typeof(object),
        typeof(AdaptiveShell),
        new FrameworkPropertyMetadata(null, OnContentChanged));

    /// <summary>Identifies the <see cref="PlaylistTitle"/> dependency property.</summary>
    public static readonly DependencyProperty PlaylistTitleProperty = DependencyProperty.Register(
        nameof(PlaylistTitle),
        typeof(string),
        typeof(AdaptiveShell),
        new FrameworkPropertyMetadata("Wicker [PT]", OnPlaylistTitleChanged));

    /// <summary>Identifies the <see cref="CastState"/> dependency property.</summary>
    public static readonly DependencyProperty CastStateProperty = DependencyProperty.Register(
        nameof(CastState),
        typeof(CastState),
        typeof(AdaptiveShell),
        new FrameworkPropertyMetadata(CastState.Disconnected, OnCastStateChanged));

    /// <summary>Identifies the <see cref="NotificationCount"/> dependency property.</summary>
    public static readonly DependencyProperty NotificationCountProperty = DependencyProperty.Register(
        nameof(NotificationCount),
        typeof(int),
        typeof(AdaptiveShell),
        new FrameworkPropertyMetadata(0, OnNotificationCountChanged));

    /// <summary>Identifies the <see cref="ProfileInitial"/> dependency property.</summary>
    public static readonly DependencyProperty ProfileInitialProperty = DependencyProperty.Register(
        nameof(ProfileInitial),
        typeof(string),
        typeof(AdaptiveShell),
        new FrameworkPropertyMetadata("R", OnProfileChanged));

    /// <summary>Identifies the <see cref="ProfileImageSource"/> dependency property.</summary>
    public static readonly DependencyProperty ProfileImageSourceProperty = DependencyProperty.Register(
        nameof(ProfileImageSource),
        typeof(ImageSource),
        typeof(AdaptiveShell),
        new FrameworkPropertyMetadata(null, OnProfileChanged));

    /// <summary>Identifies the <see cref="HeaderTitle"/> dependency property.</summary>
    public static readonly DependencyProperty HeaderTitleProperty = DependencyProperty.Register(
        nameof(HeaderTitle),
        typeof(string),
        typeof(AdaptiveShell),
        new FrameworkPropertyMetadata("ADAPTIVE SHELL PREVIEW", OnHeaderChanged));

    /// <summary>Identifies the <see cref="HeaderSubtitle"/> dependency property.</summary>
    public static readonly DependencyProperty HeaderSubtitleProperty = DependencyProperty.Register(
        nameof(HeaderSubtitle),
        typeof(string),
        typeof(AdaptiveShell),
        new FrameworkPropertyMetadata("Layout prototype · no services connected", OnHeaderChanged));

    /// <summary>Identifies the <see cref="IsTopBarVisible"/> dependency property.</summary>
    public static readonly DependencyProperty IsTopBarVisibleProperty = DependencyProperty.Register(
        nameof(IsTopBarVisible),
        typeof(bool),
        typeof(AdaptiveShell),
        new FrameworkPropertyMetadata(true, OnTopBarLayoutChanged));

    /// <summary>Identifies the <see cref="Destination"/> dependency property.</summary>
    public static readonly DependencyProperty DestinationProperty = DependencyProperty.Register(
        nameof(Destination),
        typeof(TopBarContext),
        typeof(AdaptiveShell),
        new FrameworkPropertyMetadata(TopBarContext.Default, OnDestinationChanged));

    public AdaptiveShell()
    {
        InitializeComponent();

        // Wire up NavigationRail events
        NavigationRailHost.NavigationRequested += OnNavigationRailNavigationRequested;

        // Wire up TopBar events
        TopBarHost.PlaylistClicked += OnPlaylistClicked;
        TopBarHost.CastClicked += OnCastClicked;
        TopBarHost.PlaylistPickerClicked += OnPlaylistPickerClicked;
        TopBarHost.NotificationsClicked += OnNotificationsClicked;
        TopBarHost.MoreClicked += OnMoreClicked;

        // Ensure event subscriptions are cleaned up when the shell is unloaded
        Unloaded += OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        CleanupEventSubscriptions();
        Unloaded -= OnUnloaded;
    }

    /// <summary>
    /// Explicitly cleans up event subscriptions (for test scenarios where Unloaded may not fire).
    /// </summary>
    public void CleanupEventSubscriptions()
    {
        // Unsubscribe from NavigationRail events
        NavigationRailHost.NavigationRequested -= OnNavigationRailNavigationRequested;

        // Unsubscribe from TopBar events
        TopBarHost.PlaylistClicked -= OnPlaylistClicked;
        TopBarHost.CastClicked -= OnCastClicked;
        TopBarHost.PlaylistPickerClicked -= OnPlaylistPickerClicked;
        TopBarHost.NotificationsClicked -= OnNotificationsClicked;
        TopBarHost.MoreClicked -= OnMoreClicked;
    }

    /// <summary>The currently selected destination; drives the rail active button style and icon stroke.</summary>
    public NavigationItem ActiveNavigationItem
    {
        get => (NavigationItem)GetValue(ActiveNavigationItemProperty);
        set => SetValue(ActiveNavigationItemProperty, value);
    }

    /// <summary>
    /// When true, the TopBar overlays the content region: the header row collapses
    /// to zero height, the bar spans both rows at the top (ZIndex above content)
    /// and its chrome turns transparent, so the content backdrop shows behind it.
    /// The host enables this only for the real adaptive Home (Step 3B.3); the
    /// default false keeps the opaque fixed bar for Settings, fallback and preview.
    /// </summary>
    public bool IsTopBarOverlaid
    {
        get => (bool)GetValue(IsTopBarOverlaidProperty);
        set => SetValue(IsTopBarOverlaidProperty, value);
    }

    /// <summary>
    /// When false, the shell TopBar is hidden entirely and the header row collapses,
    /// so the hosted page's own header is the single coherent hierarchy. The host
    /// enables this only for the real adaptive Settings (Step 3B.4), whose page
    /// already provides back/title/breadcrumb; the default true keeps the bar
    /// everywhere else (Home overlay, fallbacks, mock preview).
    /// </summary>
    public bool IsTopBarVisible
    {
        get => (bool)GetValue(IsTopBarVisibleProperty);
        set => SetValue(IsTopBarVisibleProperty, value);
    }

    private static void OnTopBarOverlaidChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AdaptiveShell shell)
        {
            shell.UpdateTopBarLayout();
        }
    }

    private static void OnTopBarLayoutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AdaptiveShell shell)
        {
            shell.UpdateTopBarLayout();
        }
    }

    /// <summary>Applies the combined TopBar visibility/overlay layout state.</summary>
    private void UpdateTopBarLayout()
    {
        if (TopBarHost is null)
        {
            return;
        }

        var overlaid = IsTopBarOverlaid;
        TopBarHost.Visibility = IsTopBarVisible ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRowSpan(TopBarHost, overlaid ? 2 : 1);
        TopBarHost.VerticalAlignment = overlaid ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        TopBarHost.IsChromeTransparent = overlaid;
        if (ShellGrid?.RowDefinitions.Count > 0)
        {
            ShellGrid.RowDefinitions[0].Height =
                !IsTopBarVisible || overlaid ? new GridLength(0) : GridLength.Auto;
        }
    }

    /// <summary>The hosted content (e.g., HomeView), shown in the content region.</summary>
    public new object? Content
    {
        get => GetValue(ContentProperty);
        set => SetValue(ContentProperty, value);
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

    /// <summary>Optional left header title (preview-only mock content by default).</summary>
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
    /// Destination-aware presentation mode forwarded to <see cref="TopBarHost"/>, so the
    /// Top Bar shows only the controls that make sense for the active destination.
    /// </summary>
    public TopBarContext Destination
    {
        get => (TopBarContext)GetValue(DestinationProperty);
        set => SetValue(DestinationProperty, value);
    }

    /// <summary>Raised when the navigation rail requests a destination change.</summary>
    public event EventHandler<NavigationItem>? NavigationRequested;

    /// <summary>Raised when the playlist pill is clicked.</summary>
    public event EventHandler? PlaylistClicked;

    /// <summary>Raised when the cast tool is clicked.</summary>
    public event EventHandler? CastClicked;

    /// <summary>Raised when the playlist picker pill is clicked.</summary>
    public event EventHandler? PlaylistPickerClicked;

    /// <summary>Raised when the notifications tool is clicked.</summary>
    public event EventHandler? NotificationsClicked;

    /// <summary>Raised when the "More" avatar is clicked.</summary>
    public event EventHandler? MoreClicked;

    private static void OnActiveNavigationItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AdaptiveShell shell && shell.NavigationRailHost is not null)
        {
            shell.NavigationRailHost.ActiveItem = (NavigationItem)e.NewValue;
        }
    }

    private static void OnContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AdaptiveShell shell && shell.ContentHost is not null)
        {
            shell.ContentHost.Content = e.NewValue;
        }
    }

    private static void OnPlaylistTitleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AdaptiveShell shell && shell.TopBarHost is not null)
        {
            shell.TopBarHost.PlaylistTitle = (string?)e.NewValue;
        }
    }

    private static void OnCastStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AdaptiveShell shell && shell.TopBarHost is not null)
        {
            shell.TopBarHost.CastState = (CastState)e.NewValue;
        }
    }

    private static void OnNotificationCountChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AdaptiveShell shell && shell.TopBarHost is not null)
        {
            shell.TopBarHost.NotificationCount = (int)e.NewValue;
        }
    }

    private static void OnProfileChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AdaptiveShell shell && shell.TopBarHost is not null)
        {
            shell.TopBarHost.ProfileInitial = shell.ProfileInitial;
            shell.TopBarHost.ProfileImageSource = shell.ProfileImageSource;
        }
    }

    private static void OnHeaderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AdaptiveShell shell && shell.TopBarHost is not null)
        {
            shell.TopBarHost.HeaderTitle = shell.HeaderTitle;
            shell.TopBarHost.HeaderSubtitle = shell.HeaderSubtitle;
        }
    }

    private static void OnDestinationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AdaptiveShell shell && shell.TopBarHost is not null)
        {
            shell.TopBarHost.Destination = shell.Destination;
        }
    }

    private void OnNavigationRailNavigationRequested(object? sender, NavigationItem item)
    {
        ActiveNavigationItem = item;
        NavigationRequested?.Invoke(this, item);
    }

    private void OnPlaylistClicked(object? sender, EventArgs e) => PlaylistClicked?.Invoke(this, EventArgs.Empty);
    private void OnCastClicked(object? sender, EventArgs e) => CastClicked?.Invoke(this, EventArgs.Empty);
    private void OnPlaylistPickerClicked(object? sender, EventArgs e) => PlaylistPickerClicked?.Invoke(this, EventArgs.Empty);
    private void OnNotificationsClicked(object? sender, EventArgs e) => NotificationsClicked?.Invoke(this, EventArgs.Empty);
    private void OnMoreClicked(object? sender, EventArgs e) => MoreClicked?.Invoke(this, EventArgs.Empty);
}
