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
