using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows.Automation;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Interop;
using Microsoft.Win32;
using OwnTV.Application.Files;
using OwnTV.Application.Ports;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Files;
using OwnTV.Core.Playback;
using OwnTV.Core.Ports;
using OwnTV.Core.Sports;
using OwnTV.Desktop.App.Localization;
using OwnTV.Desktop.App.Interop;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Infrastructure.Storage;
using EpgGuideRequest = OwnTV.Core.Ports.GuideWindow;
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Path = System.Windows.Shapes.Path;

namespace OwnTV.Desktop.App.Views;

public partial class MainWindow : Window
{
    private readonly AppServices _services;
    private readonly ShellMetrics _shellMetrics;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _searchTimer;
    private readonly GuideView _guideView;
    private readonly LiveView _liveView;
    private readonly SportsView _sportsView;
    private readonly MoviesView _moviesView;
    private readonly MoviesView _seriesView;
    private SettingsView? _settingsView;
    private readonly MoreView _moreView;
    private readonly FilesView _filesView;
    private readonly ServersView _serversView;
    private readonly MoreLeafView _moreLeafView;
    private readonly LocalSyncView _localSyncView;
    private readonly PlayerView _playerView;
    private readonly List<HomeHero> _heroes = [];

    // AdaptiveShell Home integration
    private HomeView? _adaptiveHomeView;
    private AdaptiveUnavailableView? _adaptiveUnavailableView;
    private HomeDataLoader? _homeDataLoader;
    private HomeLoadCoordinator<HomeNavigationState, HomeLoadData>? _homeLoadCoordinator;

    private List<ChannelNode> _channels = [];
    private Dictionary<string, ChannelNode> _channelsByKey = new(StringComparer.Ordinal);
    private IReadOnlyList<ProviderNode> _providers = [];
    private string _liveCategoryOrder = string.Empty;
    private CancellationTokenSource? _reload;
    private bool _loadedOnce;
    private int _heroIndex;
    private readonly HashSet<string> _favoriteKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activePlaybackKeys = new(StringComparer.Ordinal);
    private readonly ProfileUiLoadGuard _profileUiLoadGuard = new();
    private readonly ProfileUiLoadGuard _legacyHomeRefreshGuard = new();
    private FavoriteToggleWorkflow? _favoriteToggleWorkflow;
    private ProfilePickerView? _profilePicker;
    private bool _startupGatePending;
    private bool _startupLoadDone;

    // Window-lifetime shutdown state (Step 10A): set in OnClosed before any cancellation,
    // so asynchronous continuations resuming afterwards never touch UI or start a Home load.
    private bool _isClosed;
    private CancellationTokenSource? _lifetimeCts = new();

    // AdaptiveShell Home integration: pending navigation (viewport captured right before the
    // reload that follows a favorite toggle) is owned by _homeLoadCoordinator, bound to
    // exactly one load generation and profile context.
    private ShellView _view = ShellView.Home;
    private ShellView _returnView = ShellView.Home;
    private Channel? _currentChannel;
    private bool _navigatingFromPlayer;
    private bool _heroHover;
    private bool _heroHasLogo;
    private readonly IDisposable _sportsHomeDemand;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly StatusSink _status = new();

    private static TranslationSource T => TranslationSource.Instance;

    /// <summary>Development-only opt-in flag that shows the adaptive shell instead of the legacy shell.</summary>
    private const string AdaptiveShellIntegrationFlag = "--adaptive-shell-integration";

    /// <summary>
    /// True only when <c>--adaptive-shell-integration</c> was passed at startup (opt-in,
    /// development only). Normal startup keeps the legacy Canvas/Viewbox shell unchanged.
    /// </summary>
    public bool UseAdaptiveShell { get; } = Environment.GetCommandLineArgs()
        .Any(arg => string.Equals(arg, AdaptiveShellIntegrationFlag, StringComparison.Ordinal));

    public MainWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();
        _shellMetrics = (ShellMetrics)FindResource("ShellMetrics");

        // AdaptiveShell integration preparation (opt-in --adaptive-shell-integration):
        // wire its events and show the correct shell. Legacy startup is unaffected.
        AdaptiveShellHost.NavigationRequested += OnAdaptiveNavigationRequested;
        AdaptiveShellHost.PlaylistClicked += OnAdaptivePlaylistClicked;
        AdaptiveShellHost.CastClicked += OnAdaptiveTopBarUnsupported;
        AdaptiveShellHost.PlaylistPickerClicked += OnAdaptivePlaylistPickerClicked;
        AdaptiveShellHost.NotificationsClicked += OnAdaptiveTopBarUnsupported;
        AdaptiveShellHost.MoreClicked += OnAdaptiveMoreClicked;
        // Mirror the legacy shell's startup state until the first profile/catalog
        // load replaces it (LoadProfileAsync / RefreshHomeAsync keep both in sync).
        AdaptiveShellHost.PlaylistTitle = PlaylistPillText.Text;
        SetAvatarInitial(null);
        RefreshShellVisibility();

        _guideView = new GuideView(services);
        GuidePanel.Children.Add(_guideView);
        _liveView = new LiveView();
        LivePanel.Children.Add(_liveView);
        _liveView.ChannelRequested += OnLiveChannelRequested;
        _liveView.GuideRequested += (_, _) => Navigate(ShellView.Guide);
        _sportsHomeDemand = services.Sports.Activate(SportsDemand.HomeRow);
        _sportsView = new SportsView(services);
        SportsPanel.Children.Add(_sportsView);
        _sportsView.ChannelRequested += (_, channel) => _ = OpenChannelAsync(channel, GetCategory(channel));
        _sportsView.SettingsRequested += OnSportsSettingsRequested;
        _moviesView = new MoviesView(services, VodKind.Movie);
        MoviesPanel.Children.Add(_moviesView);
        _moviesView.PlaybackRequested += OnVodPlaybackRequested;
        _moviesView.StatusMessage += OnVodStatus;
        _seriesView = new MoviesView(services, VodKind.Series);
        SeriesPanel.Children.Add(_seriesView);
        _seriesView.PlaybackRequested += OnVodPlaybackRequested;
        _seriesView.StatusMessage += OnVodStatus;
        // SettingsView is created lazily on first navigation to keep startup work off the critical path.
        _moreView = new MoreView(services);
        MorePanel.Children.Add(_moreView);
        _moreView.SettingsRequested += OnMoreSettingsRequested;
        _moreView.ProfilesRequested += OnMoreProfilesRequested;
        _moreView.DownloadsRequested += OnMoreDownloadsRequested;
        _moreView.FavoritesRequested += OnMoreFavoritesRequested;
        _moreView.HistoryRequested += OnMoreHistoryRequested;
        _moreView.BackupRequested += OnMoreBackupRequested;
        _moreView.FilesRequested += OnMoreFilesRequested;
        _moreView.ServersRequested += OnMoreServersRequested;
        _moreView.LocalSyncRequested += OnMoreLocalSyncRequested;
        _moreView.LogRequested += OnMoreLogRequested;
        _moreView.AboutRequested += OnMoreAboutRequested;
        _moreLeafView = new MoreLeafView(services);
        MoreLeafPanel.Children.Add(_moreLeafView);
        _moreLeafView.BackRequested += OnMoreLeafBackRequested;
        _moreLeafView.TitleRequested += OnMoreLeafTitleRequested;
        _moreLeafView.ChannelRequested += OnMoreLeafChannelRequested;
        _moreLeafView.BackupImportRequested += OnMoreBackupImportRequested;
        _localSyncView = new LocalSyncView(services);
        LocalSyncPanel.Children.Add(_localSyncView);
        _filesView = new FilesView(services);
        FilesPanel.Children.Add(_filesView);
        _filesView.PlaybackRequested += OnFilesPlaybackRequested;
        _filesView.StatusMessage += OnVodStatus;
        _filesView.BackRequested += OnFilesBackRequested;
        _serversView = new ServersView(services);
        ServersPanel.Children.Add(_serversView);
        _serversView.SmbPlaybackRequested += OnServersSmbPlaybackRequested;
        _serversView.WebDavPlaybackRequested += OnServersWebDavPlaybackRequested;
        _serversView.JellyfinPlaybackRequested += OnServersJellyfinPlaybackRequested;
        _serversView.StatusMessage += OnVodStatus;
        _localSyncView.BackRequested += OnLocalSyncBackRequested;
        _playerView = new PlayerView(services);
        WindowRoot.Children.Add(_playerView);

        // Profile picker (Mobile ProfileGate): hosted in the topmost overlay layer.
        // Created here, not in XAML, because the view needs AppServices.
        _profilePicker = new ProfilePickerView(services);
        _profilePicker.ProfileChosen += OnProfileChosen;
        _profilePicker.AddProfileRequested += OnAddProfileRequested;
        _profilePicker.Closed += (_, _) => HideProfilePicker();
        ProfilePickerOverlay.Children.Insert(0, _profilePicker);

        // AdaptiveShell Home integration: initialize HomeDataLoader with existing services
        if (UseAdaptiveShell)
        {
            _homeDataLoader = new HomeDataLoader(_services);
        }
        _playerView.ChannelNeighbour = FindChannelNeighbour;
        _playerView.ChannelRequested = channel => _ = OpenChannelAsync(channel, GetCategory(channel));
        _playerView.IsFavorite = channel => _favoriteKeys.Contains(WatchKey(channel));
        _playerView.FavoriteChanged = async (channel, favorite) =>
        {
            var key = WatchKey(channel);
            if (favorite)
            {
                _favoriteKeys.Add(key);
            }
            else
            {
                _favoriteKeys.Remove(key);
            }

            await _services.ChannelFavorites
                .SetAsync(_services.CurrentProfile?.Id ?? 1, key, channel.Name, favorite)
                .ConfigureAwait(true);
            _status.Text = T.Get(favorite ? "Home.FavoriteOn" : "Home.FavoriteOff");
            ShowHero();
        };
        _liveView.IsFavorite = _playerView.IsFavorite;
        _liveView.FavoriteChanged = _playerView.FavoriteChanged;
        _liveView.EpgNowNextProvider = async (channel, ct) =>
        {
            // Same window/query as the player header (PlayerView.LoadEpgAsync): programmes
            // from 10 minutes ago over the next 3 hours, keyed by the native-id prefix.
            var key = channel.Id.NativeId.Split('#')[0];
            var from = DateTimeOffset.UtcNow.AddMinutes(-10);
            var programmes = new List<Programme>();
            await foreach (var programme in _services.Programmes.StreamAsync(
                               new EpgGuideRequest([key], from, from.AddHours(3)), ct))
            {
                programmes.Add(programme);
            }

            var nowUtc = DateTimeOffset.UtcNow;
            return (programmes.FirstOrDefault(p => p.StartUtc <= nowUtc && p.EndUtc > nowUtc),
                programmes.Where(p => p.StartUtc > nowUtc).OrderBy(p => p.StartUtc).FirstOrDefault());
        };
        // Per-row current programmes: same store seam, one batched query per
        // materialized batch instead of a query per row.
        _liveView.EpgNowProgrammesProvider = (channels, ct) => _services.NowProgrammesAsync(channels, ct);
        _playerView.BackRequested += OnPlayerBack;
        BackNavigation.NonVisualSurfacePressHandler = _playerView.TryHandleMouseBackPress;
        _guideView.CatchupRequested += OnGuideCatchup;
        _guideView.ChannelRequested += OnGuideChannelRequested;

        CountText.Text = T.Get("Main.ChannelsCount", 0);
        ApplyScale(services.UiPreferences);
        ApplyHomeSettings();

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _searchTimer.Tick += OnSearchTimerTick;

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += OnClockTick;
        UpdateClock();

        _statusTimer.Tick += OnStatusTimerTick;
        _status.OnMessage = ShowStatus;

        Loaded += OnLoaded;
        IsVisibleChanged += OnVisibleChanged;
        SizeChanged += OnShellSized;
        StateChanged += OnShellStateChanged;
        SourceInitialized += OnSourceInitialized;
        Closing += OnClosing;
        Closed += OnClosed;
        T.LanguageChanged += OnLanguageChanged;
        _services.CatalogChanged += OnCatalogChanged;
        _services.ProgressChanged += OnProgressChanged;
        _services.UiPreferencesChanged += OnUiPreferencesChanged;
        _services.GeneralSettingsChanged += OnGeneralSettingsChanged;
        _services.ProfilesChanged += OnProfilesChanged;
        _services.SportsNotifier.Alerted += OnSportsAlert;
        _services.RecordingManager.ReminderDue += OnReminderDue;
        _services.RecordingManager.RecordingChanged += OnRecordingChanged;
        ApplyFeatureVisibility();
    }

    /// <summary>Shows a transient status message (replaces the former title-bar StatusText).</summary>
    private void ShowStatus(string message)
    {
        if (_isClosed || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        StatusToastText.Text = message;
        StatusToast.Visibility = Visibility.Visible;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    private void OnStatusTimerTick(object? sender, EventArgs e)
    {
        _statusTimer.Stop();
        StatusToast.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Write-only sink kept so the many existing <c>_status.Text = ...</c> call sites stay
    /// untouched after the title-bar <c>StatusText</c> control was removed.
    /// </summary>
    private sealed class StatusSink
    {
        public Action<string>? OnMessage { get; set; }

        public string Text
        {
            set
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    OnMessage?.Invoke(value);
                }
            }
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loadedOnce)
        {
            return;
        }

        _loadedOnce = true;
        _clockTimer.Start();
        AutoSyncMenu.IsChecked = _services.Preferences.AutoSyncEnabled;

        // Startup gate (Mobile MobileShell.kt:165-183 + Core profileGateRequired):
        // with more than one profile, or a single PIN-locked one, the chooser is
        // shown instead of the app — no catalog/profile load runs behind it.
        // A single unlocked profile enters directly, as before.
        var profiles = await _services.Profiles.ListAsync();
        if (ProfilePickerView.GateRequired(profiles))
        {
            _startupGatePending = true;
            await ShowProfilePickerAsync(allowDismiss: false);
            return;
        }

        Navigate(ShellView.Home);
        await FinishStartupLoadAsync();
    }

    private void OnSportsAlert(object? sender, MatchAlert alert) => Dispatcher.BeginInvoke(() =>
        _status.Text = string.Format(
            CultureInfo.CurrentCulture,
            T.Get("Sports.AlertToast"),
            alert.Match.LeagueName,
            T.Get("Sports.Alert." + alert.Kind)));

    private void OnReminderDue(object? sender, OwnTV.Core.Ports.RecordingSchedule schedule) =>
        Dispatcher.BeginInvoke(() => _status.Text = string.Format(
            CultureInfo.CurrentCulture,
            T.Get("Home.ReminderDue"),
            schedule.ChannelName,
            schedule.Title));

    private void OnRecordingChanged(object? sender, OwnTV.Core.Ports.LocalRecording recording)
    {
        if (recording.State is OwnTV.Core.Ports.LocalRecordingState.Recording or
            OwnTV.Core.Ports.LocalRecordingState.Refused)
        {
            Dispatcher.BeginInvoke(() => _status.Text = string.Format(
                CultureInfo.CurrentCulture,
                T.Get("Home.RecordingChanged"),
                recording.Title,
                ServiceErrors.Format(recording.Error) is { Length: > 0 } error
                    ? error
                    : T.Get("Home.RecordingActive")));
        }
    }

    private async Task LoadProfileAsync()
    {
        var cancellationToken = _lifetimeCts?.Token ?? CancellationToken.None;
        await _profileUiLoadGuard.RunAsync(
            _services.CaptureProfileContext,
            async (context, token) =>
            {
                var profile = await _services.Profiles.CurrentAsync(token).ConfigureAwait(true);
                if (profile is not null &&
                    (profile.Id != context.ProfileId || profile.IsKids != context.KidsOnly))
                {
                    return ProfileUiLoadResult.Inconsistent;
                }

                var favoriteKeys = new List<string>();
                foreach (var favorite in await _services.ChannelFavorites
                             .ListAsync(profile?.Id ?? 1, token)
                             .ConfigureAwait(true))
                {
                    favoriteKeys.Add(favorite.Key);
                }

                var first = profile?.Name?.TrimStart().FirstOrDefault();
                var avatarInitial = first is { } initial
                    ? char.ToUpperInvariant(initial).ToString()
                    : null;
                return new ProfileUiLoadResult(true, favoriteKeys, avatarInitial);
            },
            result => result.IsConsistent,
            PublishProfileUi,
            PublishProfileUiFallback,
            () => _isClosed,
            cancellationToken);
    }

    private void OnProfilesChanged(object? sender, EventArgs e)
    {
        if (_isClosed)
        {
            return;
        }

        OnUiThread(() =>
        {
            if (_isClosed)
            {
                return;
            }

            // Startup gate pending: no profile/catalog load runs behind the
            // "Who's watching?" chooser (Mobile shows it instead of the app).
            if (_startupGatePending)
            {
                return;
            }

            _ = LoadProfileAsync();
            _ = ReloadAsync();
            _ = RefreshHomeAsync(CancellationToken.None);
            if (_view == ShellView.Movies)
            {
                _ = _moviesView.RefreshAsync();
            }
            else if (_view == ShellView.Series)
            {
                _ = _seriesView.RefreshAsync();
            }
            else if (_view == ShellView.MoreLeaf)
            {
                _ = _moreLeafView.RefreshAsync();
            }
            else if (_view == ShellView.Files)
            {
                _filesView.Refresh();
            }
            else if (_view == ShellView.Servers)
            {
                _serversView.Refresh();
            }

            // AppServices raises ProfilesChanged only after ProfileContextApplier has applied the
            // new effective context (and Latest-check passed), so CaptureProfileContext() here
            // already reflects the applied context. A notification whose effective context
            // (ProfileId, Version, KidsOnly) did not change — rename of the active profile or
            // create/update/delete of a non-active one — must not cancel the current Home load,
            // discard pending navigation restoration, or start a new load. An effective change
            // invalidates the current load and any pending restoration (the previous profile's
            // viewport must never be restored into this profile's Home), even when Home is
            // hidden; a fresh load starts only when Home is active. With no coordinator yet
            // there is no load to preserve, so the first-load behaviour is kept.
            var contextChanged = _homeLoadCoordinator is null
                                 || _homeLoadCoordinator.InvalidateForProfileChangeIfContextChanged();

            // AdaptiveShell Home integration: refresh home data only on an effective change
            if (contextChanged && UseAdaptiveShell && _view == ShellView.Home)
            {
                BeginHomeLoad();
            }
        });
    }

    private void SetAvatarInitial(string? initial)
    {
        SetAvatarInitial(ProfileButton, initial);
        SetAvatarInitial(HomeAvatar, initial);
        AdaptiveShellHost.ProfileInitial = initial;
        // Profile image source not exposed via IProfileRepository. Falls back to ProfileInitial.
        AdaptiveShellHost.ProfileImageSource = null;
        _settingsView?.SetProfileInitial(initial);
    }

    /// <summary>Both the rail avatar and the Home header avatar share the same template parts.</summary>
    private static void SetAvatarInitial(Button button, string? initial)
    {
        var template = button.Template;
        if (template?.FindName("ProfileInitial", button) is not TextBlock text ||
            template.FindName("ProfileFallback", button) is not Path fallback)
        {
            return;
        }

        if (string.IsNullOrEmpty(initial))
        {
            text.Text = string.Empty;
            text.Visibility = Visibility.Collapsed;
            fallback.Visibility = Visibility.Visible;
        }
        else
        {
            text.Text = initial;
            text.Visibility = Visibility.Visible;
            fallback.Visibility = Visibility.Collapsed;
        }
    }

    private void PublishProfileUi(ProfileUiLoadResult result)
    {
        _favoriteKeys.Clear();
        foreach (var key in result.FavoriteKeys)
        {
            _favoriteKeys.Add(key);
        }

        SetAvatarInitial(result.AvatarInitial);
        _liveView.RefreshFavoriteStars();
    }

    private void PublishProfileUiFallback()
    {
        // The avatar is decorative: keep the silhouette and leave no partial keys behind.
        Debug.WriteLine("Could not load the shell avatar profile: keeping fallback state.");
        _favoriteKeys.Clear();
        SetAvatarInitial(null);
        _liveView.RefreshFavoriteStars();
    }

    private sealed record ProfileUiLoadResult(
        bool IsConsistent,
        IReadOnlyList<string> FavoriteKeys,
        string? AvatarInitial)
    {
        public static ProfileUiLoadResult Inconsistent { get; } = new(false, [], null);
    }

    private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            _playerView.Resume();
        }
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is not null)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
        }
        else if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private static T? FindAncestor<T>(DependencyObject element) where T : DependencyObject
    {
        var current = element;
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnToggleMaximize(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized
        ? WindowState.Normal
        : WindowState.Maximized;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(handle)?.AddHook(OnWindowMessage);
    }

    private IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0018 && wParam != IntPtr.Zero)
        {
            _playerView.Resume();
        }

        if (msg != 0x0083 || lParam == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        if (WindowState != WindowState.Maximized)
        {
            return IntPtr.Zero;
        }

        var clientRect = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.RECT>(lParam);
        var work = System.Windows.Forms.Screen.FromHandle(hwnd).Bounds;
        clientRect.Left = work.Left;
        clientRect.Top = work.Top;
        clientRect.Right = work.Right;
        clientRect.Bottom = work.Bottom;
        System.Runtime.InteropServices.Marshal.StructureToPtr(clientRect, lParam, false);
        handled = true;
        return IntPtr.Zero;
    }

    private enum ShellView
    {
        Home,
        Live,
        Sports,
        Search,
        Guide,
        Movies,
        Series,
        Settings,
        More,
        LocalSync,
        MoreLeaf,
        Files,
        Servers
    }

    /// <summary>
    /// Shows exactly one shell (or none while the player owns the window). The legacy
    /// Canvas/Viewbox shell stays the default; the adaptive shell only appears with the
    /// opt-in <c>--adaptive-shell-integration</c> flag. Null-safe for the constructor,
    /// where the player view does not exist yet.
    /// </summary>
    private void RefreshShellVisibility() => ApplyShellVisibility(_playerView?.IsActive == true);

    private void ApplyShellVisibility(bool playerActive)
    {
        var showAdaptive = UseAdaptiveShell && !playerActive;
        ShellViewbox.Visibility = playerActive || UseAdaptiveShell
            ? Visibility.Collapsed
            : Visibility.Visible;
        AdaptiveShellHost.Visibility = showAdaptive ? Visibility.Visible : Visibility.Collapsed;
        // Keep the TopBar below the adaptive window-chrome strip while it is shown.
        AdaptiveShellHost.Margin = showAdaptive ? new Thickness(0, 36, 0, 0) : new Thickness(0);
        AdaptiveChromeBar.Visibility = showAdaptive ? Visibility.Visible : Visibility.Collapsed;
    }

    private static NavigationItem ToNavigationItem(ShellView view) => view switch
    {
        ShellView.Search => NavigationItem.Search,
        ShellView.Live => NavigationItem.LiveTV,
        ShellView.Sports => NavigationItem.Sports,
        ShellView.Guide => NavigationItem.TVGuide,
        ShellView.Movies => NavigationItem.Movies,
        ShellView.Series => NavigationItem.Series,
        // Settings is a More destination in the legacy shell (no rail item of its own).
        ShellView.More or ShellView.LocalSync or ShellView.MoreLeaf or ShellView.Settings or ShellView.Files or ShellView.Servers
            => NavigationItem.More,
        _ => NavigationItem.Home,
    };

    private void OnAdaptiveNavigationRequested(object? sender, NavigationItem item)
    {
        switch (item)
        {
            case NavigationItem.Search:
                Navigate(ShellView.Search);
                break;
            case NavigationItem.Home:
                Navigate(ShellView.Home);
                break;
            case NavigationItem.LiveTV:
                // Same destination choice as the legacy Live rail button.
                Navigate(_services.GeneralSettings.Get("live_opens_in") == "guide"
                    ? ShellView.Guide
                    : ShellView.Live);
                break;
            case NavigationItem.Sports:
                Navigate(ShellView.Sports);
                break;
            case NavigationItem.TVGuide:
                Navigate(ShellView.Guide);
                break;
            case NavigationItem.Movies:
                Navigate(ShellView.Movies);
                break;
            case NavigationItem.Series:
                Navigate(ShellView.Series);
                break;
            case NavigationItem.Downloads:
                Navigate(ShellView.Movies);
                _moviesView.ShowDownloads();
                // Navigate syncs the rail to Movies; Downloads is a Movies state, so
                // restore its own rail highlight afterwards (as the legacy button does).
                AdaptiveShellHost.ActiveNavigationItem = NavigationItem.Downloads;
                // The fallback shown by Navigate still names Movies (ShowDownloads ran
                // after it); rename it to the destination the user actually picked.
                if (_adaptiveUnavailableView is not null &&
                    ReferenceEquals(AdaptiveShellHost.Content, _adaptiveUnavailableView))
                {
                    _adaptiveUnavailableView.DestinationTitle = DestinationTitleFor(NavigationItem.Downloads);
                }
                break;
            case NavigationItem.More:
                Navigate(ShellView.More);
                break;
        }
    }

    // TopBar actions reuse the legacy shell handlers so the adaptive shell behaves
    // exactly like the Canvas/Viewbox shell: the playlist pill and picker open the
    // same destination as the legacy playlist pill, and the avatar opens the same
    // PIN-gated profile settings as the legacy profile buttons.
    /// <summary>
    /// Playlist pill click from AdaptiveShell TopBar.
    /// Reuses the legacy playlist pill handler which navigates to More (the legacy
    /// playlist pill destination). This matches legacy shell behavior.
    /// </summary>
    private void OnAdaptivePlaylistClicked(object? sender, EventArgs e) =>
        OnPlaylistPillClick(this, new RoutedEventArgs());

    /// <summary>
    /// Playlist picker click from AdaptiveShell TopBar.
    /// <para>
    /// Playlist picker UI not implemented in production. Current behavior matches
    /// playlist pill (navigate to More) for consistency with legacy shell.
    /// </para>
    /// <para>
    /// No production playlist picker view exists - <c>MoreLeafKind</c> enum has no
    /// <c>Playlists</c> value. Legacy behavior: both pill and picker navigate to More.
    /// </para>
    /// </summary>
    private void OnAdaptivePlaylistPickerClicked(object? sender, EventArgs e) =>
        OnPlaylistPillClick(this, new RoutedEventArgs());

    /// <summary>
    /// More button click from AdaptiveShell TopBar.
    /// Reuses the legacy profile click handler which opens the switch-profile
    /// picker (same as the legacy profile buttons in the rail and Home header).
    /// </summary>
    private void OnAdaptiveMoreClicked(object? sender, EventArgs e) =>
        OnProfileClick(this, new RoutedEventArgs());

    /// <summary>
    /// Cast and Notifications buttons from AdaptiveShell TopBar.
    /// <para>
    /// No production cast service or notification center exists. TopBar DPs remain
    /// Disconnected/0.
    /// </para>
    /// <para>
    /// The legacy shell has no cast service/device picker and no notification centre
    /// (alerts only ever surface as transient status toasts), so these stay deliberate
    /// no-ops.
    /// </para>
    /// </summary>
    private void OnAdaptiveTopBarUnsupported(object? sender, EventArgs e) { }

    private void Navigate(ShellView view)
    {
        if (view == ShellView.Sports && !FeatureVisibility.Enabled(RolloutFeature.F7, _services.GeneralSettings))
        {
            view = ShellView.Home;
        }

        if (_playerView.IsActive)
        {
            _navigatingFromPlayer = true;
            _playerView.Close();
            _navigatingFromPlayer = false;
        }

        // The mobile app closes the pairing window when Local sync is left.
        if (_view == ShellView.LocalSync && view != ShellView.LocalSync)
        {
            _localSyncView.StopHosting();
        }

        _view = view;
        RefreshShellVisibility();
        HomePanel.Visibility = view == ShellView.Home ? Visibility.Visible : Visibility.Collapsed;
        CatalogPanel.Visibility = view == ShellView.Search ? Visibility.Visible : Visibility.Collapsed;
        LivePanel.Visibility = view == ShellView.Live ? Visibility.Visible : Visibility.Collapsed;
        SportsPanel.Visibility = view == ShellView.Sports ? Visibility.Visible : Visibility.Collapsed;
        GuidePanel.Visibility = view == ShellView.Guide ? Visibility.Visible : Visibility.Collapsed;
        MoviesPanel.Visibility = view == ShellView.Movies ? Visibility.Visible : Visibility.Collapsed;
        SeriesPanel.Visibility = view == ShellView.Series ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = view == ShellView.Settings ? Visibility.Visible : Visibility.Collapsed;
        MorePanel.Visibility = view == ShellView.More ? Visibility.Visible : Visibility.Collapsed;
        LocalSyncPanel.Visibility = view == ShellView.LocalSync ? Visibility.Visible : Visibility.Collapsed;
        MoreLeafPanel.Visibility = view == ShellView.MoreLeaf ? Visibility.Visible : Visibility.Collapsed;
        FilesPanel.Visibility = view == ShellView.Files ? Visibility.Visible : Visibility.Collapsed;
        ServersPanel.Visibility = view == ShellView.Servers ? Visibility.Visible : Visibility.Collapsed;

        SetActive(NavSearch, view == ShellView.Search);
        SetActive(NavHome, view == ShellView.Home);
        SetActive(NavLive, view == ShellView.Live);
        SetActive(NavSports, view == ShellView.Sports);
        SetActive(NavGuide, view == ShellView.Guide);
        SetActive(NavMovies, view == ShellView.Movies);
        SetActive(NavSeries, view == ShellView.Series);
        SetActive(NavDownloads, view == ShellView.Movies && _moviesView.HasDownloads);
        SetActive(NavMore, view is ShellView.More or ShellView.LocalSync or ShellView.MoreLeaf or ShellView.Files or ShellView.Servers);
        if (UseAdaptiveShell)
        {
            AdaptiveShellHost.ActiveNavigationItem = ToNavigationItem(view);
            // Real adaptive Home only: let its backdrop extend behind the TopBar
            // (Step 3B.3). Every other destination keeps the opaque fixed bar.
            AdaptiveShellHost.IsTopBarOverlaid = view == ShellView.Home;
            // Settings provides its own back/title header; hide the shell bar there
            // so the adaptive Settings page has one coherent header (Step 3B.4).
            AdaptiveShellHost.IsTopBarVisible = view != ShellView.Settings;
            // Contextual Top Bar: Home keeps its playlist/profile actions; Settings and
            // fallback destinations hide irrelevant playlist controls and unsupported
            // cast/notifications actions so nothing appears functional but silent.
            AdaptiveShellHost.Destination = view switch
            {
                ShellView.Home => TopBarContext.Home,
                ShellView.Settings => TopBarContext.Settings,
                ShellView.Movies or ShellView.Series or ShellView.Live or ShellView.Guide or ShellView.Sports or ShellView.Files or ShellView.Servers => TopBarContext.Browse,
                _ => TopBarContext.Unavailable,
            };
        }

        if (view == ShellView.Search)
        {
            Dispatcher.BeginInvoke(new Action(() => SearchBox.Focus()));
        }

        // AdaptiveShell Home integration: host HomeView and load real data
        if (UseAdaptiveShell && view == ShellView.Home)
        {
            EnsureAdaptiveHomeView();
            AdaptiveShellHost.Content = _adaptiveHomeView;
            BeginHomeLoad();
        }
        else if (UseAdaptiveShell && view == ShellView.Movies)
        {
            // Real browse page: the existing MoviesView (already wired to services,
            // playback and status events) is reparented into the adaptive content
            // host, following the Settings pattern. Downloads reaches this same
            // state via OnAdaptiveNavigationRequested (ShowDownloads).
            AttachAdaptiveVodView(_moviesView, MoviesPanel);
        }
        else if (UseAdaptiveShell && view == ShellView.Series)
        {
            AttachAdaptiveVodView(_seriesView, SeriesPanel);
        }
        else if (UseAdaptiveShell && view == ShellView.Live)
        {
            AttachAdaptiveContent(_liveView, LivePanel);
        }
        else if (UseAdaptiveShell && view == ShellView.Guide)
        {
            AttachAdaptiveContent(_guideView, GuidePanel);
        }
        else if (UseAdaptiveShell && view == ShellView.Sports)
        {
            AttachAdaptiveContent(_sportsView, SportsPanel);
        }
        else if (UseAdaptiveShell && view == ShellView.More)
        {
            AttachAdaptiveContent(_moreView, MorePanel);
        }
        else if (UseAdaptiveShell && view == ShellView.Files)
        {
            AttachAdaptiveContent(_filesView, FilesPanel);
        }
        else if (UseAdaptiveShell && view == ShellView.Servers)
        {
            AttachAdaptiveContent(_serversView, ServersPanel);
        }
        else if (UseAdaptiveShell && view != ShellView.Settings)
        {
            // Other destinations have no adaptive page yet (their legacy panels stay
            // collapsed); show the explicit unavailable fallback instead of retaining
            // a Home/Settings page as if it were current, or leaving the region blank.
            AdaptiveShellHost.Content = EnsureAdaptiveUnavailableView(view);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosed && ReferenceEquals(AdaptiveShellHost.Content, _adaptiveUnavailableView))
                {
                    _adaptiveUnavailableView?.TryFocusGoHomeButton();
                }
            }));
        }

        if (view == ShellView.Sports)
        {
            _ = _sportsView.RefreshAsync();
        }

        if (view == ShellView.Guide)
        {
            _ = _guideView.RefreshAsync();
        }

        if (view == ShellView.Movies && !_moviesView.HasSnapshot)
        {
            _ = _moviesView.RefreshAsync();
        }

        if (view == ShellView.Series && !_seriesView.HasSnapshot)
        {
            _ = _seriesView.RefreshAsync();
        }

        if (view == ShellView.Settings)
        {
            var settingsView = EnsureSettingsView();
            AttachSettingsView();
            _ = settingsView.RefreshAsync();
        }

        if (view == ShellView.More)
        {
            _ = _moreView.RefreshAsync();
        }

        if (view == ShellView.LocalSync)
        {
            _ = _localSyncView.RefreshAsync();
        }

        if (view == ShellView.Files)
        {
            _filesView.Show();
        }

        if (view == ShellView.Servers)
        {
            _serversView.Show();
        }
    }

    /// <summary>
    /// Ensures the adaptive HomeView exists, configured for production use (no mock chrome).
    /// </summary>
    private void EnsureAdaptiveHomeView()
    {
        if (_adaptiveHomeView is not null)
        {
            return;
        }

        _adaptiveHomeView = new HomeView
        {
            ShowMockChrome = false
        };

        // Subscribe to HomeView events (interaction integration is a separate task;
        // these are no-op placeholders per requirements)
        _adaptiveHomeView.HeroActionRequested += OnAdaptiveHomeHeroActionRequested;
        _adaptiveHomeView.ContentActionRequested += OnAdaptiveHomeContentActionRequested;
    }

    /// <summary>Display name of an adaptive destination, as shown by the unavailable fallback.</summary>
    private static string DestinationTitleFor(NavigationItem item) => item switch
    {
        NavigationItem.Search => "Search",
        NavigationItem.LiveTV => "Live TV",
        NavigationItem.Sports => "Sports",
        NavigationItem.TVGuide => "TV Guide",
        NavigationItem.Movies => "Movies",
        NavigationItem.Series => "Series",
        NavigationItem.Downloads => "Downloads",
        NavigationItem.More => "More",
        _ => "Home",
    };

    /// <summary>
    /// Ensures the single adaptive unavailable fallback exists, retitles it for
    /// <paramref name="view"/> and returns it. Downloads is a Movies state, so an
    /// already-open downloads sheet keeps the Downloads name; the Downloads rail
    /// case renames it explicitly after <c>ShowDownloads()</c>.
    /// </summary>
    private AdaptiveUnavailableView EnsureAdaptiveUnavailableView(ShellView view)
    {
        if (_adaptiveUnavailableView is null)
        {
            _adaptiveUnavailableView = new AdaptiveUnavailableView();
            _adaptiveUnavailableView.GoHomeRequested += OnAdaptiveUnavailableGoHomeRequested;
        }

        _adaptiveUnavailableView.DestinationTitle =
            view == ShellView.Movies && _moviesView.HasDownloads
                ? DestinationTitleFor(NavigationItem.Downloads)
                : DestinationTitleFor(ToNavigationItem(view));
        return _adaptiveUnavailableView;
    }

    private void OnAdaptiveUnavailableGoHomeRequested(object? sender, EventArgs e) =>
        Navigate(ShellView.Home);

    /// <summary>
    /// Handles HomeView hero actions (Play, Trailer, Versions, Details, FavoriteToggle).
    /// Maps Play/Trailer to existing playback logic; Versions/Details/FavoriteToggle are no-ops (reserved for future).
    /// </summary>
    private async void OnAdaptiveHomeHeroActionRequested(object? sender, HomeHeroActionEventArgs e)
    {
        if (e?.Hero is null)
        {
            return;
        }

        var hero = e.Hero;
        var itemKey = hero.ItemKey.Value;

        try
        {
            switch (e.Action)
            {
                case HeroAction.Play:
                case HeroAction.Trailer:
                    // Guard against duplicate playback requests for the same item (Play/Trailer only)
                    if (!_activePlaybackKeys.Add(itemKey))
                    {
                        return; // Already in-flight for this item
                    }
                    try
                    {
                        if (e.Action == HeroAction.Play)
                        {
                            await HandleHeroPlayAsync(hero, itemKey);
                        }
                        else
                        {
                            await HandleHeroTrailerAsync(hero, itemKey);
                        }
                    }
                    finally
                    {
                        _activePlaybackKeys.Remove(itemKey);
                    }
                    break;

                case HeroAction.Versions:
                    // Not implemented - reserved for future
                    break;

                case HeroAction.Details:
                    // Not implemented - reserved for future
                    break;

                case HeroAction.FavoriteToggle:
                    {
                        // Status reported inside helper
                        _ = await HandleFavoriteToggleAsync(hero.ItemKey).ConfigureAwait(true);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            _status.Text = T.Get("Common.Error", ex.Message);
        }
    }

    /// <summary>
    /// Handles HomeView content row actions (Select, Play, FavoriteToggle).
    /// Maps Play to existing playback logic; Select/FavoriteToggle are no-ops (reserved for future).
    /// </summary>
    private async void OnAdaptiveHomeContentActionRequested(object? sender, HomeContentActionEventArgs e)
    {
        if (e?.Item is null)
        {
            return;
        }

        var item = e.Item;
        var itemKey = item.ItemKey.Value;

        // Guard against duplicate playback requests for the same item
        if (e.Action == ContentAction.Play && !_activePlaybackKeys.Add(itemKey))
        {
            return; // Already in-flight for this item
        }

        try
        {
            switch (e.Action)
            {
                case ContentAction.Select:
                    // Selection event fires correctly - no additional handling needed
                    // Reserved for future navigation/details integration
                    break;

                case ContentAction.Play:
                    await HandleContentPlayAsync(item, itemKey);
                    break;

                case ContentAction.FavoriteToggle:
                    {
                        // Status reported inside helper; episode → parent resolution is
                        // owned by FavoriteToggleWorkflow/VodTargetResolver.
                        _ = await HandleFavoriteToggleAsync(item.ItemKey).ConfigureAwait(true);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            _status.Text = T.Get("Common.Error", ex.Message);
        }
        finally
        {
            if (e.Action == ContentAction.Play)
            {
                _activePlaybackKeys.Remove(itemKey);
            }
        }
    }

    /// <summary>
    /// Handles favorite toggle persistence for both Hero and Content items via
    /// <see cref="FavoriteToggleWorkflow"/>: the workflow owns profile-context capture,
    /// episode→parent resolution, the per-title guard, persistence and confirmation.
    /// Navigation capture and Home reload happen here only on confirmed success in the
    /// still-current context; the coordinator binds the captured navigation to the reload
    /// generation it creates.
    /// </summary>
    private async Task<bool> HandleFavoriteToggleAsync(VodKey itemKey, CancellationToken ct = default)
    {
        if (_isClosed)
        {
            return false;
        }

        _favoriteToggleWorkflow ??= new FavoriteToggleWorkflow(
            _services.VodLibrary, _services.VodQuery, _services.CaptureProfileContext);

        // Default to the window-lifetime token so OnClosed cancels an in-flight toggle where
        // possible. Cancellation is best-effort: a write already in progress may still land on
        // the captured profile (never redirected); the guard below then suppresses all UI and
        // reload side effects.
        if (ct == default)
        {
            ct = _lifetimeCts?.Token ?? CancellationToken.None;
        }

        var result = await _favoriteToggleWorkflow.ToggleAsync(itemKey.Value, ct).ConfigureAwait(true);

        if (_isClosed)
        {
            // Window closed while the toggle was in flight: no status update, no navigation
            // capture, no Home reload — regardless of the outcome (success, failure, cancel).
            return result.Status is FavoriteToggleStatus.Succeeded
                   or FavoriteToggleStatus.PersistedStaleContext;
        }

        switch (result.Status)
        {
            case FavoriteToggleStatus.Succeeded:
                if (_services.CaptureProfileContext() != result.Context)
                {
                    return true; // Persisted + confirmed, but stale now: silent, no navigation/reload.
                }

                PendingHomeNavigationRequest<HomeNavigationState>? pendingRequest = null;
                if (_adaptiveHomeView is not null && UseAdaptiveShell)
                {
                    pendingRequest = new PendingHomeNavigationRequest<HomeNavigationState>(
                        result.Context,
                        _adaptiveHomeView.CaptureNavigationState());
                }

                _status.Text = T.Get(result.NewFavoriteState == true ? "Home.FavoriteOn" : "Home.FavoriteOff");
                BeginHomeLoad(pendingRequest);
                return true;
            case FavoriteToggleStatus.TargetNotFound:
                _status.Text = T.Get("Common.Error", "Content not available");
                return false;
            case FavoriteToggleStatus.VerificationFailed:
                _status.Text = T.Get("Common.Error", "Favorite persistence verification failed");
                return false;
            case FavoriteToggleStatus.Failed:
                _status.Text = T.Get("Common.Error", result.ErrorMessage ?? string.Empty);
                return false;
            case FavoriteToggleStatus.PersistedStaleContext:
                return true; // Write landed on the captured profile; no toast/navigation for the new profile.
            default: // AlreadyInProgress, AbortedStaleContext, Cancelled: silent.
                return false;
        }
    }

    /// <summary>
    /// Handles Hero Play action by resolving the VodTitle and playing it (movie or series).
    /// Mirrors existing <see cref="PlayVodAsync"/> logic for hero items.
    /// <para>
    /// Note: <see cref="HomeHeroItem"/> does not carry specific episode information (season/episode numbers).
    /// For series, this plays from the resume position of the series title. The legacy <see cref="OnHeroPlay"/>
    /// uses <c>HomeVodTile.Episode</c> for precise episode playback; if series-specific hero episodes
    /// become a requirement, extend <see cref="HomeHeroItem"/> with optional <c>SeasonNumber</c>/<c>EpisodeNumber</c> fields.
    /// </para>
    /// </summary>
    private async Task HandleHeroPlayAsync(HomeHeroItem hero, string itemKey)
    {
        var profileId = _services.VodLibrary.ProfileId;
        var title = await _services.VodLibrary.GetAsync(hero.ItemKey).ConfigureAwait(true);
        if (title is null)
        {
            _status.Text = T.Get("Common.Error", "Content not available");
            return;
        }

        // Check if hero has an associated episode (series with specific episode)
        var streamUrl = title.StreamUrl;
        var resume = Math.Max(0, await _services.VodLibrary.GetResumeSecondsAsync(itemKey, profileId).ConfigureAwait(true) - 10);
        var playback = await _services.VodPlaybackResolver.ResolveAsync(
            streamUrl, movieId: title.Kind == VodKind.Movie ? title.Key.NativeId : null).ConfigureAwait(true);
        await _services.VodLibrary.RecordHistoryAsync(title, profileId).ConfigureAwait(true);

        await OpenVodPlaybackAsync(new VodPlaybackRequest(
            playback,
            title.Name,
            itemKey,
            resume,
            snapshot => SaveVodProgress(itemKey, snapshot, profileId),
            ct => _services.VodPlaybackResolver.ResolveAsync(
                streamUrl, ct, movieId: title.Kind == VodKind.Movie ? title.Key.NativeId : null)));
    }

    /// <summary>
    /// Handles Hero Trailer action by playing the trailer URL if available.
    /// Mirrors existing <see cref="OnHeroTrailer"/> logic.
    /// </summary>
    private async Task HandleHeroTrailerAsync(HomeHeroItem hero, string itemKey)
    {
        if (!hero.HasTrailer || string.IsNullOrWhiteSpace(hero.TrailerUrl))
        {
            _status.Text = T.Get("Movies.NoTrailer");
            return;
        }

        try
        {
            await OpenVodPlaybackAsync(new VodPlaybackRequest(
                new ResolvedPlayback(hero.TrailerUrl, null, null),
                (hero.Title ?? hero.ItemKey.Value) + " · " + T.Get("Movies.Trailer"),
                itemKey + ":trailer",
                0,
                _ => { },
                null,
                ForceInternalPlayer: true));
        }
        catch (OperationCanceledException)
        {
            // Ignored
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to launch trailer", ex);
            _status.Text = T.Get("Common.Error", ex.Message);
        }
    }

    /// <summary>
    /// Handles Content Play action by resolving the VodTitle and playing it (movie, series, or episode).
    /// Mirrors existing <see cref="PlayVodTileAsync"/> logic for content row items.
    /// </summary>
    private async Task HandleContentPlayAsync(HomeContentItem item, string itemKey)
    {
        var profileId = _services.VodLibrary.ProfileId;
        var title = await _services.VodLibrary.GetAsync(item.ItemKey).ConfigureAwait(true);
        if (title is null)
        {
            _status.Text = T.Get("Common.Error", "Content not available");
            return;
        }

        // If it's an episode with season/episode numbers, find and play that specific episode
        if (item.IsEpisode && item.SeasonNumber.HasValue && item.EpisodeNumber.HasValue)
        {
            var episodes = await _services.VodLibrary.ListEpisodesAsync(title.Key).ConfigureAwait(true);
            var episode = episodes.FirstOrDefault(e =>
                e.SeasonNumber == item.SeasonNumber.Value &&
                e.EpisodeNumber == item.EpisodeNumber.Value);

            if (episode is not null)
            {
                var episodeItemKey = title.Key.Value + ":" + episode.NativeId;
                var episodePlayback = await _services.VodPlaybackResolver.ResolveAsync(episode.StreamUrl, isEpisode: true, episodeNumber: episode.EpisodeNumber).ConfigureAwait(true);
                await _services.VodLibrary.RecordHistoryAsync(title, profileId).ConfigureAwait(true);

                await OpenVodPlaybackAsync(new VodPlaybackRequest(
                    episodePlayback,
                    title.Name + " · " + episode.Name,
                    episodeItemKey,
                    0, // Episodes start from beginning
                    snapshot => SaveVodProgress(episodeItemKey, snapshot, profileId),
                    ct => _services.VodPlaybackResolver.ResolveAsync(episode.StreamUrl, ct, isEpisode: true, episodeNumber: episode.EpisodeNumber)));
                return;
            }
        }

        // Otherwise play the title from resume position (ResumeSeconds already adjusted in presentation model)
        var resume = item.ResumeSeconds;
        var streamUrl = title.StreamUrl;
        var titlePlayback = await _services.VodPlaybackResolver.ResolveAsync(
            streamUrl, movieId: title.Kind == VodKind.Movie ? title.Key.NativeId : null).ConfigureAwait(true);
        await _services.VodLibrary.RecordHistoryAsync(title, profileId).ConfigureAwait(true);

        await OpenVodPlaybackAsync(new VodPlaybackRequest(
            titlePlayback,
            title.Name,
            itemKey,
            resume,
            snapshot => SaveVodProgress(itemKey, snapshot, profileId),
            ct => _services.VodPlaybackResolver.ResolveAsync(
                streamUrl, ct, movieId: title.Kind == VodKind.Movie ? title.Key.NativeId : null)));
    }

    /// <summary>
    /// Starts or restarts a Home data load through the <see cref="HomeLoadCoordinator{HomeNavigationState, HomeLoadData}"/>:
    /// the coordinator owns the generation, cancellation token lifecycle, pending navigation
    /// and profile-context validation previously tracked by independent fields here.
    /// </summary>
    private void BeginHomeLoad(PendingHomeNavigationRequest<HomeNavigationState>? pendingRequest = null)
    {
        if (_isClosed || _homeDataLoader is null || _adaptiveHomeView is null)
        {
            return;
        }

        _homeLoadCoordinator ??= new HomeLoadCoordinator<HomeNavigationState, HomeLoadData>(
            _services.CaptureProfileContext,
            LoadHomeDataAsync,
            new HomeLoadCallbacks<HomeNavigationState, HomeLoadData>(
                OnStarted: OnHomeLoadStarted,
                OnSuccess: ApplyHomeLoadResult,
                OnError: OnHomeLoadError));
        _homeLoadCoordinator.BeginLoad(pendingRequest);
    }

    private void OnHomeLoadStarted()
    {
        if (_adaptiveHomeView is null)
        {
            return;
        }

        _adaptiveHomeView.HeroLoadingState = HomeLoadingState.Loading;
        _adaptiveHomeView.RowsLoadingState = HomeLoadingState.Loading;
        _adaptiveHomeView.ErrorMessage = null;
    }

    private async Task<HomeLoadData> LoadHomeDataAsync(CancellationToken ct, int generation)
    {
        // Step 11B.6E-B opt-in test gate: capture the context bound to THIS generation by
        // the coordinator (never substitute a newer one). Disabled unless the harness sets
        // OWNTV_HOME_LOAD_GATE_DIR on this process; then strict no-op (see HomeLoadTestGate).
        var coordinator = _homeLoadCoordinator
            ?? throw new InvalidOperationException("Home load started without a coordinator.");
        if (coordinator.CurrentGeneration != generation)
        {
            throw new InvalidOperationException(
                $"Home load generation mismatch: coordinator={coordinator.CurrentGeneration}, requested={generation}.");
        }

        var capturedContext = coordinator.CurrentContext;
        await HomeLoadTestGate.RecordStartedAsync(generation, capturedContext, ct).ConfigureAwait(true);
        (IReadOnlyList<HomeHeroItem> Heroes, HomeContentRows ContentRows) loaded;
        try
        {
            loaded = await _homeDataLoader!.LoadAsync(ct, generation).ConfigureAwait(true);
        }
        catch
        {
            HomeLoadTestGate.AbandonOperation(generation, capturedContext);
            throw;
        }

        var (heroes, contentRows) = loaded;
        await HomeLoadTestGate.WaitBeforeReturnAsync(
            generation,
            capturedContext,
            () => _homeLoadCoordinator is not null && _homeLoadCoordinator.IsCurrent(generation, capturedContext),
            ct).ConfigureAwait(true);
        return new HomeLoadData(heroes, contentRows);
    }

    private void ApplyHomeLoadResult(HomeLoadData data, PendingHomeNavigation<HomeNavigationState>? pending)
    {
        var homeView = _adaptiveHomeView;
        if (homeView is null)
        {
            return;
        }

        homeView.Heroes = data.Heroes;
        homeView.ContentRows = data.ContentRows;
        homeView.ErrorMessage = null;
        homeView.HeroLoadingState = HomeLoadingState.Loaded;
        homeView.RowsLoadingState = HomeLoadingState.Loaded;

        // Hero index selection is owned solely by HomeView.RestoreNavigationState
        // (VodKey precedence over the captured numeric index); no competing assignment here.
        // Restoration is deferred until after layout: the pending state is captured locally
        // (generation/context/view identity) because the coordinator clears its ownership
        // right after this callback, and the callback revalidates at execution time.
        if (pending is not null)
        {
            var pendingGeneration = pending.Generation;
            var pendingContext = pending.Context;
            var scheduledView = homeView;
            homeView.RestoreNavigationStateAfterLayout(
                pending.Navigation,
                canRestore: () => _homeLoadCoordinator is not null &&
                                   _homeLoadCoordinator.IsCurrent(pendingGeneration, pendingContext) &&
                                   ReferenceEquals(_adaptiveHomeView, scheduledView) &&
                                   _view == ShellView.Home,
                canRestoreFocus: () => IsActive && WindowState != WindowState.Minimized);
        }
    }

    private void OnHomeLoadError(Exception ex)
    {
        if (_adaptiveHomeView is null)
        {
            return;
        }

        _adaptiveHomeView.ErrorMessage = ex.Message;
        _adaptiveHomeView.HeroLoadingState = HomeLoadingState.Error;
        _adaptiveHomeView.RowsLoadingState = HomeLoadingState.Error;
    }

    private void SetActive(Button button, bool active)
    {
        // Legacy rail buttons are hidden in adaptive mode; their highlight is driven by
        // AdaptiveShell.ActiveNavigationItem instead (synced in Navigate).
        if (UseAdaptiveShell)
        {
            return;
        }

        button.Style = (Style)FindResource(active ? "NavButtonActive" : "NavButton");
    }

    private void OnNavigateHome(object sender, RoutedEventArgs e) => Navigate(ShellView.Home);

    private void OnNavigateLive(object sender, RoutedEventArgs e) => Navigate(
        _services.GeneralSettings.Get("live_opens_in") == "guide" ? ShellView.Guide : ShellView.Live);

    private void OnLiveChannelRequested(object? sender, Channel channel) =>
        _ = OpenChannelAsync(channel, GetCategory(channel));

    private void OnNavigateSports(object sender, RoutedEventArgs e) => Navigate(ShellView.Sports);

    private void OnSportsSettingsRequested(object? sender, EventArgs e)
    {
        EnsureSettingsView().OpenSports();
        Navigate(ShellView.Settings);
    }

    private void OnNavigateSearch(object sender, RoutedEventArgs e) => Navigate(ShellView.Search);

    private void OnNavigateGuide(object sender, RoutedEventArgs e) => Navigate(ShellView.Guide);

    // More is a destination of its own, as in OwnTV Mobile; Settings is one of its rows.
    private void OnNavigateMore(object sender, RoutedEventArgs e) => Navigate(ShellView.More);

    private async void OnMoreSettingsRequested(object? sender, EventArgs e) => await OpenSettingsAsync();

    private void OnMoreProfilesRequested(object? sender, EventArgs e) => OpenMoreLeaf(MoreLeafKind.Profiles);

    private void OnMoreFavoritesRequested(object? sender, EventArgs e) => OpenMoreLeaf(MoreLeafKind.Favorites);

    private void OnMoreHistoryRequested(object? sender, EventArgs e) => OpenMoreLeaf(MoreLeafKind.History);

    private void OnMoreBackupRequested(object? sender, EventArgs e) => OpenMoreLeaf(MoreLeafKind.Backup);

    private void OnMoreDownloadsRequested(object? sender, EventArgs e) => OpenMoreLeaf(MoreLeafKind.Downloads);

    private void OnMoreFilesRequested(object? sender, EventArgs e) => Navigate(ShellView.Files);

    private void OnMoreServersRequested(object? sender, EventArgs e) => Navigate(ShellView.Servers);

    private void OnServersSmbPlaybackRequested(object? sender, ServersView.SmbPlaybackRequest request) =>
        _ = PlaySmbFileAsync(request.Session, request.Credentials);

    private void OnServersWebDavPlaybackRequested(object? sender, ServersView.WebDavPlaybackRequest request) =>
        _ = PlayWebDavFileAsync(request.Session, request.Credentials);

    private void OnServersJellyfinPlaybackRequested(object? sender, JellyfinLibraryService.PlaybackSession session) =>
        _ = PlayJellyfinAsync(session);

    private void OnFilesBackRequested(object? sender, EventArgs e) => Navigate(ShellView.More);

    private void OnFilesPlaybackRequested(object? sender, LocalFilesService.PlaybackSession session) =>
        _ = PlayLocalFileAsync(session);

    private void OpenMoreLeaf(MoreLeafKind kind)
    {
        Navigate(ShellView.MoreLeaf);
        _moreLeafView.Show(kind);
    }

    private void OnMoreLeafBackRequested(object? sender, EventArgs e) => Navigate(ShellView.More);

    private void OnMoreLeafTitleRequested(object? sender, VodTitle title)
    {
        var view = title.Kind == VodKind.Movie ? _moviesView : _seriesView;
        Navigate(title.Kind == VodKind.Movie ? ShellView.Movies : ShellView.Series);
        view.Open(title);
    }

    private async void OnMoreLeafChannelRequested(object? sender, Channel channel) =>
        await OpenChannelAsync(channel, GetCategory(channel));

    private void OnMoreBackupImportRequested(object? sender, EventArgs e) =>
        OnImportBackup(this, new RoutedEventArgs());

    private void OnMoreLocalSyncRequested(object? sender, EventArgs e) => Navigate(ShellView.LocalSync);

    private void OnLocalSyncBackRequested(object? sender, EventArgs e) => Navigate(ShellView.More);

    private void OnMoreLogRequested(object? sender, EventArgs e) => OpenMoreLeaf(MoreLeafKind.ErrorLog);

    private void OnMoreAboutRequested(object? sender, EventArgs e) => OpenMoreLeaf(MoreLeafKind.About);

    /// <summary>Creates the Settings view on first use instead of on the startup critical path.</summary>
    private SettingsView EnsureSettingsView()
    {
        if (_settingsView is null)
        {
            _settingsView = new SettingsView(_services);
            _settingsView.BackToMoreRequested += OnSettingsBackToMoreRequested;
            ProfileButton.ApplyTemplate();
            _settingsView.SetProfileInitial(
                (ProfileButton.Template?.FindName("ProfileInitial", ProfileButton) as TextBlock)?.Text);
        }

        AttachSettingsView();
        return _settingsView;
    }

    /// <summary>
    /// Parents the single SettingsView in the active shell: <c>AdaptiveShellHost.Content</c>
    /// in adaptive mode, otherwise the legacy <c>SettingsPanel</c>. Detaches from the other
    /// host first; a WPF element has exactly one parent at any time.
    /// </summary>
    private void AttachSettingsView()
    {
        if (_settingsView is null)
        {
            return;
        }

        if (UseAdaptiveShell)
        {
            if (SettingsPanel.Children.Contains(_settingsView))
            {
                SettingsPanel.Children.Remove(_settingsView);
            }

            if (!ReferenceEquals(AdaptiveShellHost.Content, _settingsView))
            {
                AdaptiveShellHost.Content = _settingsView;
            }
        }
        else
        {
            if (ReferenceEquals(AdaptiveShellHost.Content, _settingsView))
            {
                AdaptiveShellHost.Content = null;
            }

            if (!SettingsPanel.Children.Contains(_settingsView))
            {
                SettingsPanel.Children.Add(_settingsView);
            }
        }
    }

    /// <summary>
    /// Parents an existing legacy browse view (Movies/Series) in the adaptive content
    /// host instead of the unavailable fallback. The view keeps the service wiring made
    /// at construction (playback/status events); attaching only changes its visual
    /// parent, detach-first because a WPF element has exactly one parent. Adaptive
    /// mode is opt-in at startup and never switches at runtime, so the legacy panel
    /// keeps the view in non-adaptive mode untouched.
    /// </summary>
    private void AttachAdaptiveVodView(MoviesView view, System.Windows.Controls.Panel legacyPanel) =>
        AttachAdaptiveContent(view, legacyPanel);

    /// <summary>
    /// Parents an existing legacy destination view in the adaptive content host
    /// instead of the unavailable fallback (same detach-first pattern as
    /// <see cref="AttachSettingsView"/> and <see cref="AttachAdaptiveVodView"/>).
    /// Adaptive mode is opt-in at startup and never switches at runtime, so the
    /// legacy panel keeps the view in non-adaptive mode untouched.
    /// </summary>
    private void AttachAdaptiveContent(FrameworkElement view, System.Windows.Controls.Panel legacyPanel)
    {
        if (legacyPanel.Children.Contains(view))
        {
            legacyPanel.Children.Remove(view);
        }

        if (!ReferenceEquals(AdaptiveShellHost.Content, view))
        {
            AdaptiveShellHost.Content = view;
        }
    }

    private async void OnSettingsBackToMoreRequested(object? sender, EventArgs e)
    {
        // Reached from the startup gate's Add tile: the app has not been entered
        // yet, so Back returns to the chooser, not to an unloaded shell.
        if (_startupGatePending)
        {
            await ShowProfilePickerAsync(allowDismiss: false);
            return;
        }

        Navigate(UseAdaptiveShell ? ShellView.Home : ShellView.More);
    }

    private async Task<bool> OpenSettingsAsync(string? route = null)
    {
        if (_services.SettingsLocked)
        {
            var pin = PinPrompt.Show(
                this,
                T.Get("Settings.Lock.Title"),
                T.Get("Settings.Lock.Hint"));
            if (pin is null || !await _services.VerifySettingsPinAsync(pin))
            {
                _status.Text = T.Get("Settings.Lock.Wrong");
                return false;
            }
        }

        Navigate(ShellView.Settings);
        if (route == "profiles")
        {
            _settingsView!.OpenProfiles();
        }

        return true;
    }

    private void OnNavigateMovies(object sender, RoutedEventArgs e) => Navigate(ShellView.Movies);

    private void OnNavigateSeries(object sender, RoutedEventArgs e) => Navigate(ShellView.Series);

    private void OnNavigateDownloads(object sender, RoutedEventArgs e)
    {
        Navigate(ShellView.Movies);
        _moviesView.ShowDownloads();
        SetActive(NavDownloads, true);
    }

    private void OnVodStatus(object? sender, string message) => _status.Text = message;

    private async void OnVodPlaybackRequested(object? sender, VodPlaybackRequest request) =>
        await OpenVodPlaybackAsync(request);

    /// <summary>
    /// Opens a device file through the shared player: the session already carries the file URI,
    /// resume point and queue captured by <see cref="LocalFilesService"/>; progress snapshots land
    /// in the session's captured profile, and Next advances the service-side queue.
    /// </summary>
    private async Task PlayLocalFileAsync(LocalFilesService.PlaybackSession session)
    {
        await OpenVodPlaybackAsync(new VodPlaybackRequest(
            session.Playback,
            session.Title,
            session.File.Location,
            session.StartSeconds,
            snapshot => SaveLocalFileProgress(session, snapshot),
            Refresh: null,
            Next: async ct =>
            {
                var next = await _services.LocalFiles.NextAsync(session, ct);
                if (next is null)
                {
                    return false;
                }

                await PlayLocalFileAsync(next);
                return true;
            }));
    }

    private async void SaveLocalFileProgress(LocalFilesService.PlaybackSession session, VodPlaybackSnapshot snapshot)
    {
        try
        {
            await _services.LocalFiles.SaveProgressAsync(session, snapshot).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to save local file progress.", ex);
        }
    }

    /// <summary>
    /// Opens an SMB share file through the shared player (UNC path, native mpv/SMB). The session
    /// carries the captured profile and queue; progress lands per profile exactly like device files.
    /// </summary>
    private async Task PlaySmbFileAsync(SmbFilesService.PlaybackSession session, SmbCredentials? credentials = null)
    {
        await OpenVodPlaybackAsync(new VodPlaybackRequest(
            session.Playback,
            session.Title,
            session.File.Location,
            session.StartSeconds,
            snapshot => SaveSmbFileProgress(session, snapshot),
            Refresh: null,
            Next: async ct =>
            {
                var next = await _services.SmbFiles.NextAsync(session, credentials, ct);
                if (next is null)
                {
                    return false;
                }

                await PlaySmbFileAsync(next, credentials);
                return true;
            }));
    }

    private async void SaveSmbFileProgress(SmbFilesService.PlaybackSession session, VodPlaybackSnapshot snapshot)
    {
        try
        {
            await _services.SmbFiles.SaveProgressAsync(session, snapshot).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to save SMB file progress.", ex);
        }
    }

    /// <summary>
    /// Opens a WebDAV file through the shared player (server URL + Basic header pinned to the
    /// configured host by the service). Progress lands per profile exactly like device/SMB files.
    /// </summary>
    private async Task PlayWebDavFileAsync(WebDavFilesService.PlaybackSession session, WebDavCredentials? credentials = null)
    {
        await OpenVodPlaybackAsync(new VodPlaybackRequest(
            session.Playback,
            session.Title,
            session.File.Location,
            session.StartSeconds,
            snapshot => SaveWebDavFileProgress(session, snapshot),
            Refresh: null,
            Next: async ct =>
            {
                var next = await _services.WebDavFiles.NextAsync(session, credentials, ct);
                if (next is null)
                {
                    return false;
                }

                await PlayWebDavFileAsync(next, credentials);
                return true;
            }));
    }

    private async void SaveWebDavFileProgress(WebDavFilesService.PlaybackSession session, VodPlaybackSnapshot snapshot)
    {
        try
        {
            await _services.WebDavFiles.SaveProgressAsync(session, snapshot).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to save WebDAV file progress.", ex);
        }
    }

    /// <summary>
    /// Opens a Jellyfin item through the shared player. The service session already carries the
    /// host-pinned URL+auth header and resume point; Refresh re-resolves a fresh playback URL,
    /// and progress snapshots save locally per profile and report to the server.
    /// </summary>
    private async Task PlayJellyfinAsync(JellyfinLibraryService.PlaybackSession session)
    {
        await OpenVodPlaybackAsync(new VodPlaybackRequest(
            session.Playback,
            session.Title,
            session.Item.ItemUri,
            session.StartSeconds,
            snapshot => SaveJellyfinProgress(session, snapshot),
            Refresh: ct => _services.JellyfinLibrary.RefreshPlaybackAsync(session, ct)));
    }

    private async void SaveJellyfinProgress(JellyfinLibraryService.PlaybackSession session, VodPlaybackSnapshot snapshot)
    {
        try
        {
            await _services.JellyfinLibrary.SaveProgressAsync(session, snapshot).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to save Jellyfin progress.", ex);
        }
    }

    private async Task OpenVodPlaybackAsync(VodPlaybackRequest request)
    {
        try
        {
            if (!_playerView.IsActive)
            {
                _returnView = _view;
            }

            ApplyShellVisibility(playerActive: true);
            ProgressToast.Visibility = Visibility.Collapsed;
            await _playerView.PlayVodAsync(
                request.Playback,
                request.Title,
                request.ItemKey,
                request.StartSeconds,
                request.Progress,
                request.Refresh,
                request.Next,
                request.ForceInternalPlayer,
                request.TrackKey);
        }
        catch (OperationCanceledException)
        {
            RefreshShellVisibility();
        }
        catch (Exception ex)
        {
            RefreshShellVisibility();
            _status.Text = T.Get("Common.Error", ex.Message);
        }
    }

    /// <summary>
    /// Profile avatar entry: the switch chooser (Mobile "More › Switch" ProfileGate
    /// Dialog, MobileShell.kt:184-202) over the running app. Esc/Back dismisses it;
    /// management (create/edit/delete) stays in the Settings profiles leaf, which
    /// the picker's Add tile and More › Profiles both open.
    /// </summary>
    private void OnProfileClick(object sender, RoutedEventArgs e) =>
        _ = ShowProfilePickerAsync(allowDismiss: !_startupGatePending);

    private async Task ShowProfilePickerAsync(bool allowDismiss)
    {
        if (_profilePicker is null || _isClosed)
        {
            return;
        }

        _profilePicker.AllowDismiss = allowDismiss;
        ProfilePickerOverlay.Visibility = Visibility.Visible;
        await _profilePicker.RefreshAsync();
    }

    private void HideProfilePicker()
    {
        if (!_isClosed)
        {
            ProfilePickerOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void OnProfileChosen(object? sender, Profile profile)
    {
        _ = profile;
        HideProfilePicker();
        // SwitchAsync has already raised ProfilesChanged (suppressed while the
        // startup gate was pending); finish the deferred first load exactly once.
        if (_startupGatePending && !_startupLoadDone)
        {
            _startupGatePending = false;
            Navigate(ShellView.Home);
            _ = FinishStartupLoadAsync();
        }
    }

    private async void OnAddProfileRequested(object? sender, EventArgs e)
    {
        var wasStartupGate = _startupGatePending;
        HideProfilePicker();
        // Existing management surface only: the Settings profiles leaf (its Add
        // form is the current create flow; no duplicate CRUD in the picker).
        var opened = await OpenSettingsAsync("profiles");
        if (!opened && wasStartupGate)
        {
            await ShowProfilePickerAsync(allowDismiss: false);
        }
    }

    private async Task FinishStartupLoadAsync()
    {
        if (_startupLoadDone || _isClosed)
        {
            return;
        }

        _startupLoadDone = true;
        await LoadProfileAsync();
        if (_isClosed)
        {
            return;
        }

        await ReloadAsync();
        _services.RecordingManager.ChannelLookup = key =>
            _channelsByKey.TryGetValue(key, out var node) ? node.Channel : null;
        _services.RecordingManager.Start();
    }

    private void UpdateClock() =>
        ClockText.Text = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);

    private void OnClockTick(object? sender, EventArgs e) => UpdateClock();

    private void ApplyScale(UiPreferences preferences)
    {
        var scale = preferences.Scale <= 0 ? 1 : preferences.Scale;
        const double baseWidth = 1280;
        const double baseHeight = 800;
        var aspect = WindowRoot.ActualWidth > 0 && WindowRoot.ActualHeight > 0
            ? WindowRoot.ActualWidth / WindowRoot.ActualHeight
            : baseWidth / baseHeight;

        double width;
        double height;
        if (aspect >= baseWidth / baseHeight)
        {
            height = Math.Max(baseHeight, 600);
            width = Math.Max(baseWidth, height * aspect);
        }
        else
        {
            width = Math.Max(baseWidth, 900);
            height = Math.Max(baseHeight, width / aspect);
        }

        ShellSurface.Width = width / scale;
        ShellSurface.Height = height / scale;
        _shellMetrics.Width = ShellSurface.Width;
        _shellMetrics.Height = ShellSurface.Height;
    }

    private void OnShellSized(object? sender, SizeChangedEventArgs e)
    {
        ApplyScale(_services.UiPreferences);

        // AdaptiveShell Home integration: forward actual content host width for responsive layout
        if (UseAdaptiveShell && _adaptiveHomeView is not null && AdaptiveShellHost.ContentHost is not null)
        {
            _adaptiveHomeView.UpdateResponsiveLayout(AdaptiveShellHost.ContentHost.ActualWidth);
        }
    }

    private void OnShellStateChanged(object? sender, EventArgs e)
    {
        var maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Content = maximized ? OwnTVIcons.WindowRestore : OwnTVIcons.WindowMaximize;
        var label = T.Get(maximized ? "Common.Restore" : "Common.Maximize");
        MaximizeButton.ToolTip = label;
        AutomationProperties.SetName(MaximizeButton, label);
        AdaptiveMaximizeButton.Content = maximized ? OwnTVIcons.WindowRestore : OwnTVIcons.WindowMaximize;
        AdaptiveMaximizeButton.ToolTip = label;
        AutomationProperties.SetName(AdaptiveMaximizeButton, label);
    }

    private void OnUiPreferencesChanged(object? sender, UiPreferences preferences) =>
        OnUiThread(() => ApplyScale(preferences));

    private void OnUiThread(Action action) => UiDispatch.Post(Dispatcher, action);

    private void OnProgressChanged(object? sender, UiProgress? progress) =>
        OnUiThread(() =>
        {
            if (progress is null)
            {
                ProgressToast.Visibility = Visibility.Collapsed;
                return;
            }

            ProgressTitle.Text = progress.Title;
            ProgressDetail.Text = progress.Detail;
            ProgressToast.Visibility = Visibility.Visible;
        });

    private async Task ReloadAsync()
    {
        _reload?.Cancel();
        _reload?.Dispose();
        var cts = new CancellationTokenSource();
        _reload = cts;
        var ct = cts.Token;

        var search = SearchBox.Text;
        _services.ReportProgress(T.Get("Progress.Catalog"), T.Get("Progress.Loading"));
        _status.Text = T.Get("Main.QueryingDatabase");

        try
        {
            var stopwatch = Stopwatch.StartNew();

            var (providers, count, channels) = await Task.Run(
                async () =>
                {
                    var sources = await _services.Sources.ListAsync(ct).ConfigureAwait(false);
                    var allCategories = await _services.Categories.ListAsync(null, ct).ConfigureAwait(false);
                    var categories = _services.CurrentProfile?.IsKids == true
                        ? allCategories.Where(category => !AdultCategoryClassifier.IsAdult(category.Name)).ToArray()
                        : allCategories;
                    var names = categories.ToDictionary(category => category.Id, category => category.Name);

                    var providerIndex = sources
                        .OrderBy(source => source.Name, StringComparer.CurrentCultureIgnoreCase)
                        .Select(source => new ProviderNode(source.Id, source.Name))
                        .ToDictionary(node => node.Id);
                    var providers = providerIndex.Values.ToList();

                    var categoryIndex = new Dictionary<long, CategoryNode>();
                    foreach (var category in categories)
                    {
                        if (!providerIndex.TryGetValue(category.SourceId, out var provider))
                        {
                            provider = new ProviderNode(
                                category.SourceId,
                                T.Get("Main.UnknownProvider", category.SourceId));
                            providerIndex[category.SourceId] = provider;
                            providers.Add(provider);
                        }

                        var node = new CategoryNode(category.Id, category.Name);
                        provider.Categories.Add(node);
                        categoryIndex[category.Id] = node;
                    }

                    var all = new List<ChannelNode>();
                    var filter = new ChannelFilter(null, null, search, PageSize: 2000);
                    var total = 0;
                    await foreach (var channel in _services.Channels.StreamAsync(filter, ct).ConfigureAwait(false))
                    {
                        if (!providerIndex.TryGetValue(channel.Id.SourceId, out var provider))
                        {
                            provider = new ProviderNode(
                                channel.Id.SourceId,
                                T.Get("Main.UnknownProvider", channel.Id.SourceId));
                            providerIndex[channel.Id.SourceId] = provider;
                            providers.Add(provider);
                        }

                        if (!categoryIndex.TryGetValue(channel.CategoryId, out var category))
                        {
                            category = new CategoryNode(
                                channel.CategoryId,
                                names.GetValueOrDefault(channel.CategoryId, "—"));
                            categoryIndex[channel.CategoryId] = category;
                            provider.Categories.Add(category);
                        }

                        var leaf = new ChannelNode(channel, category.Name);
                        category.Channels.Add(leaf);
                        provider.ChannelCount++;
                        all.Add(leaf);
                        total++;
                    }

                    return (providers, total, all);
                },
                ct).ConfigureAwait(true);

            ct.ThrowIfCancellationRequested();
            stopwatch.Stop();

            CatalogTree.ItemsSource = providers;
            _providers = providers;
            _liveCategoryOrder = _services.GeneralSettings.Get("live_category_order");
            _liveView.SetProviders(providers, GeneralSettingsValues.ParseCategoryOrder(_liveCategoryOrder));
            _liveView.SetLogosEnabled(_services.GeneralSettings.GetBool("channel_logos"));
            _liveView.SetChannelNumbersEnabled(_services.GeneralSettings.GetBool("channel_numbers"));
            _channels = channels;
            _channelsByKey = channels.ToDictionary(node => WatchKey(node.Channel), StringComparer.Ordinal);
            CountText.Text = T.Get("Main.ChannelsCount", count);
            TimingText.Text = $"{stopwatch.ElapsedMilliseconds:N0} ms";
            _status.Text = count == 0
                ? T.Get("Main.NoChannelsFilter")
                : T.Get("Main.ReadyChannels", count);
            EmptyState.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;

            await RefreshHomeAsync(ct);
            if (_view == ShellView.Guide)
            {
                await _guideView.RefreshAsync();
            }

            if (_view == ShellView.Settings)
            {
                await EnsureSettingsView().RefreshAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer query.
        }
        catch (Exception ex)
        {
            _status.Text = T.Get("Common.Error", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_reload, cts))
            {
                _services.ClearProgress();
            }
        }
    }

    private static string WatchKey(Channel channel) => string.Concat(
        channel.Id.SourceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ":",
        channel.Id.NativeId);

    private async Task RefreshHomeAsync(CancellationToken ct)
    {
        // C2: a dedicated guard generation (independent from C1's _profileUiLoadGuard, so a
        // legacy Home refresh never invalidates a LoadProfileAsync operation). The load phase
        // only reads data, scoped by the ProfileContext captured by the guard; every WPF
        // mutation happens synchronously in PublishLegacyHome, in the original update order.
        // A current load failure is rethrown by the fallback (preserving the original
        // propagation to ReloadAsync/OpenChannelAsync); stale, cancelled, or post-close
        // completions publish nothing.
        ExceptionDispatchInfo? loadFailure = null;
        await _legacyHomeRefreshGuard.RunAsync(
            _services.CaptureProfileContext,
            async (context, token) =>
            {
                var channelsByKey = _channelsByKey;
                var providers = _providers;
                try
                {
                    var limit = Math.Clamp(_services.GeneralSettings.GetInt("keep_watching"), 1, 8);
                    var history = await _services.WatchHistory.ListAsync(limit, token).ConfigureAwait(true);
                    var recentChannels = new List<RecentChannel>();
                    foreach (var item in history)
                    {
                        if (channelsByKey.TryGetValue(item.Key, out var node))
                        {
                            recentChannels.Add(new RecentChannel(
                                node.Channel,
                                node.Name,
                                node.Category,
                                WatchedLabel.For(item.WatchedAtUtc),
                                node.Logo));
                        }
                    }

                    var playlistTitle = providers.Count > 0
                        ? providers[0].Name
                        : T.Get("Settings.Tab.Sources");

                    var sports = FeatureVisibility.Enabled(RolloutFeature.F7, _services.GeneralSettings)
                        ? _services.Sports.HomeRow().Select(match => new HomeSportsCard(
                            match,
                            string.Join(" · ", match.Competitors.Select(competitor => competitor.Team.DisplayName)),
                            match.IsLive
                                ? match.Clock?.Display ?? match.StatusText
                                : DateTimeOffset.FromUnixTimeMilliseconds(match.StartMs).LocalDateTime
                                    .ToString("ddd HH:mm", CultureInfo.CurrentCulture))).ToArray()
                        : Array.Empty<HomeSportsCard>();

                    var vodRows = await _services.HomeLibrary
                        .BuildAsync(context.ProfileId, 8, context.KidsOnly, token)
                        .ConfigureAwait(true);

                    // Keep watching: recently watched channels + videos + series in one mixed row.
                    var keepWatching = new List<object>(recentChannels);
                    keepWatching.AddRange(vodRows.KeepWatching.Select(tile => new HomeVodCard(tile)));
                    var keepWatchingRow = keepWatching.ToArray();

                    var trending = await _services.Trending
                        .HomeAsync(context.ProfileId, context.KidsOnly, token)
                        .ConfigureAwait(true);

                    var heroes = new List<HomeHero>();
                    for (var i = 0; i < trending.Count; i++)
                    {
                        heroes.Add(BuildVodHero(trending[i], i));
                    }

                    return new LegacyHomeRefreshResult(
                        playlistTitle, sports, keepWatchingRow, vodRows, heroes);
                }
                catch (Exception ex)
                {
                    loadFailure = ExceptionDispatchInfo.Capture(ex);
                    throw;
                }
            },
            _ => true,
            PublishLegacyHome,
            () => loadFailure?.Throw(),
            () => _isClosed,
            ct);

        // Preserve ReloadAsync cancellation ownership: a superseded reload observes the same
        // OperationCanceledException as before (the guard already skipped publication).
        ct.ThrowIfCancellationRequested();
    }

    private void PublishLegacyHome(LegacyHomeRefreshResult result)
    {
        PlaylistPillText.Text = result.PlaylistTitle;
        AdaptiveShellHost.PlaylistTitle = result.PlaylistTitle;

        SportsList.ItemsSource = result.Sports;
        var sportsVisibility = result.Sports.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SportsTitle.Visibility = sportsVisibility;
        SportsList.Visibility = sportsVisibility;

        RecentList.ItemsSource = result.KeepWatchingRow;
        RecentCount.Text = result.KeepWatchingRow.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);

        SetVodRow(FavoriteMoviesTitle, FavoriteMoviesCount, FavoriteMoviesList, result.VodRows.FavoriteMovies, showResume: false);
        SetVodRow(FavoriteSeriesTitle, FavoriteSeriesCount, FavoriteSeriesList, result.VodRows.FavoriteSeries, showResume: false);
        SetVodRow(ContinueMoviesTitle, ContinueMoviesCount, ContinueMoviesList, result.VodRows.ContinueMovies, showResume: true);
        SetVodRow(ContinueSeriesTitle, ContinueSeriesCount, ContinueSeriesList, result.VodRows.ContinueSeries, showResume: true);

        _heroes.Clear();
        _heroes.AddRange(result.Heroes);
        _heroIndex = 0;
        ShowHero();

        // Re-evaluate row visibility: count 0 hides the row and its cards.
        ApplyHomeSettings();
    }

    private sealed record LegacyHomeRefreshResult(
        string PlaylistTitle,
        IReadOnlyList<HomeSportsCard> Sports,
        IReadOnlyList<object> KeepWatchingRow,
        HomeVodRows VodRows,
        IReadOnlyList<HomeHero> Heroes);

    private HomeHero BuildVodHero(HomeVodTile tile, int index)
    {
        var url = string.IsNullOrWhiteSpace(tile.TrailerKey)
            ? null
            : "https://www.youtube.com/watch?v=" + Uri.EscapeDataString(tile.TrailerKey!);
        return new HomeHero(
            T.Get("Home.TrendingEyebrow"),
            tile.Name,
            tile.Subtitle,
            string.IsNullOrWhiteSpace(tile.Overview)
                ? string.IsNullOrWhiteSpace(tile.Title.Plot)
                    ? T.Get("Home.NoSynopsis")
                    : tile.Title.Plot
                : tile.Overview,
            new LogoRequest(tile.ImageUrl, tile.Name),
            null,
            tile.Title.CategoryName,
            index,
            tile.Title,
            tile.Episode,
            tile.TrailerKey,
            url,
            tile.Favorite,
            tile.BackdropUrl ?? tile.ImageUrl,
            tile.LogoUrl,
            tile.TrendingRank);
    }

    private void OnGeneralSettingsChanged(object? sender, GeneralSettings settings)
    {
        _services.VodDownload.MaxConnectionsPerDownload = Math.Clamp(
            settings.GetInt("download_connections"),
            1,
            OwnTV.Core.Download.ConnectionRamp.MaxConnections);
        _services.VodDownload.DefaultProviderCap = Math.Clamp(
            settings.GetInt("download_provider_cap"),
            1,
            OwnTV.Core.Download.ConnectionRamp.MaxConnections);
        ApplyHomeSettings();
        _liveView.SetLogosEnabled(settings.GetBool("channel_logos"));
        _liveView.SetChannelNumbersEnabled(settings.GetBool("channel_numbers"));
        var order = settings.Get("live_category_order");
        if (!string.Equals(order, _liveCategoryOrder, StringComparison.Ordinal))
        {
            _liveCategoryOrder = order;
            _liveView.SetProviders(_providers, GeneralSettingsValues.ParseCategoryOrder(order));
        }

        _ = RefreshHomeAsync(CancellationToken.None);
        ApplyFeatureVisibility();
    }

    private void ApplyFeatureVisibility()
    {
        var sports = FeatureVisibility.Enabled(RolloutFeature.F7, _services.GeneralSettings);
        NavSports.Visibility = sports ? Visibility.Visible : Visibility.Collapsed;
        if (!sports && _view == ShellView.Sports)
        {
            Navigate(ShellView.Home);
        }
    }

    private void ApplyHomeSettings()
    {
        var general = _services.GeneralSettings;
        TimingText.Visibility = general.GetBool("measured_stats") ? Visibility.Visible : Visibility.Collapsed;
        var heroVisibility = general.GetBool("home_trending") ? Visibility.Visible : Visibility.Collapsed;
        HeroEyebrowGroup.Visibility = heroVisibility;
        ApplyHeroTitleVisibility(heroVisibility == Visibility.Visible);
        HeroMetadata.Visibility = heroVisibility;
        HeroPlay.Visibility = heroVisibility;
        HeroTrailer.Visibility = heroVisibility;
        HeroVersions.Visibility = heroVisibility;
        HeroInfo.Visibility = heroVisibility;
        HeroFavorite.Visibility = heroVisibility;
        HeroDots.Visibility = heroVisibility;
        if (heroVisibility == Visibility.Collapsed)
        {
            HeroEmptyAction.Visibility = Visibility.Collapsed;
            HeroRatingStar.Visibility = Visibility.Collapsed;
            HeroRating.Visibility = Visibility.Collapsed;
        }

        // The two hero title sizes are separate styles so FontSize follows the shell height.
        HeroTitle.Style = (Style)FindResource(
            general.Get("home_trending_style") == "strip" ? "HeroTitleStrip" : "HeroTitleLarge");
        ApplyHeroPreview();

        // Keep watching: mixed channels + videos + series; hidden when empty or disabled.
        var keepWatchingVisibility = general.GetBool("home_live_row") && RecentList.Items.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        RecentTitle.Visibility = keepWatchingVisibility;
        RecentCount.Visibility = keepWatchingVisibility;
        RecentList.Visibility = keepWatchingVisibility;

        // Movies and series are separate rows; a row with count 0 is hidden (title + cards).
        var moviesEnabled = general.GetBool("home_movies_row");
        var seriesEnabled = general.GetBool("home_series_row");
        SetRowVisibility(FavoriteMoviesTitle, FavoriteMoviesCount, FavoriteMoviesList, moviesEnabled);
        SetRowVisibility(FavoriteSeriesTitle, FavoriteSeriesCount, FavoriteSeriesList, seriesEnabled);
        SetRowVisibility(ContinueMoviesTitle, ContinueMoviesCount, ContinueMoviesList, moviesEnabled);
        SetRowVisibility(ContinueSeriesTitle, ContinueSeriesCount, ContinueSeriesList, seriesEnabled);
    }

    private static void SetRowVisibility(TextBlock title, TextBlock count, System.Windows.Controls.ListBox list, bool enabled)
    {
        var visibility = enabled && list.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        title.Visibility = visibility;
        count.Visibility = visibility;
        list.Visibility = visibility;
    }

    private void SetVodRow(
        TextBlock title,
        TextBlock count,
        System.Windows.Controls.ListBox list,
        IReadOnlyList<HomeVodTile> tiles,
        bool showResume)
    {
        list.ItemsSource = tiles.Select(tile => new HomeVodCard(tile, showResume)).ToArray();
        count.Text = tiles.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private void OnHeroPreviewEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _heroHover = true;
        ApplyHeroPreview();
    }

    private void OnHeroPreviewLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _heroHover = false;
        ApplyHeroPreview();
    }

    private void ApplyHeroPreview()
    {
        var general = _services.GeneralSettings;
        if (!general.GetBool("home_trending"))
        {
            HeroSynopsis.Visibility = Visibility.Collapsed;
            return;
        }

        var strip = general.Get("home_trending_style") == "strip";
        var preview = general.GetBool("home_hero_preview") && _heroHover;
        HeroSynopsis.Visibility = !strip || preview ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowHero()
    {
        Debug.WriteLine($"[HERO] ShowHero count={_heroes.Count} home_trending={_services.GeneralSettings.GetBool("home_trending")}");
        if (_heroes.Count == 0)
        {
            ShowTrendingEmptyState();
            return;
        }

        var hero = _heroes[Math.Clamp(_heroIndex, 0, _heroes.Count - 1)];
        var enabled = _services.GeneralSettings.GetBool("home_trending");
        Debug.WriteLine($"[HERO] index={_heroIndex} title={hero.Title} backdrop={hero.BackdropUrl ?? "<null>"} logo={hero.LogoUrl ?? "<null>"}");
        // hero-eyebrow-proposta: `#1 in Trending - Movies` / `#x in Trending - Series`.
        // The number is the TMDB daily Trending feed rank stored on the snapshot (not the
        // local hero index); Movies vs Series comes from VodTitle.Kind.
        var kindLabel = hero.Vod?.Kind == VodKind.Series ? "Series" : "Movies";
        var heroNumber = hero.TrendingRank > 0 ? hero.TrendingRank : hero.Index + 1;
        HeroEyebrow.Text = $"#{heroNumber} in Trending - {kindLabel}";
        HeroTitle.Text = hero.Title;
        HeroMetadata.Text = hero.Metadata;
        HeroSynopsis.Text = hero.Synopsis;

        // TMDB rating from the title; the star chip only exists when a score is known.
        var rating = hero.Vod?.Rating ?? 0;
        var hasRating = enabled && rating > 0;
        HeroRating.Text = hasRating
            ? rating.ToString("0.0", CultureInfo.CurrentCulture)
            : string.Empty;
        HeroRatingStar.Visibility = hasRating ? Visibility.Visible : Visibility.Collapsed;
        HeroRating.Visibility = hasRating ? Visibility.Visible : Visibility.Collapsed;
        HeroEyebrowGroup.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        // hero-versoes-proposta button is rendered (icon only); its functionality is
        // not implemented yet (see ToDo.md).
        HeroVersions.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        HeroPlay.IsEnabled = hero.Channel is not null || hero.Vod is not null;
        HeroTrailer.IsEnabled = hero.HasTrailer;
        HeroTrailer.Opacity = 1;
        HeroInfo.IsEnabled = true;
        HeroFavorite.IsEnabled = hero.Channel is not null || hero.Vod is not null;
        HeroEmptyAction.Visibility = Visibility.Collapsed;
        HeroPlay.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        HeroTrailer.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        HeroInfo.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        HeroFavorite.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        HeroDots.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        // TMDB backdrop -> HeroBackdrop; TMDB title logo -> replaces title text (hero-texto/text59).
        SetHeroBackdrop(hero.BackdropUrl);
        _heroHasLogo = false;
        SetHeroTitleLogo(hero.LogoUrl, enabled);
        ApplyHeroTitleVisibility(enabled);
        var favorite = hero.Channel is { } heroChannel && _favoriteKeys.Contains(WatchKey(heroChannel)) ||
                       hero.Vod is not null && hero.Favorite;
        HeroFavorite.Style = (Style)FindResource(
            favorite ? "HeroFavoriteActiveButton" : "HeroFavoriteButton");

        for (var i = 0; i < HeroDots.Children.Count; i++)
        {
            if (HeroDots.Children[i] is Button dot)
            {
                dot.Visibility = i < _heroes.Count ? Visibility.Visible : Visibility.Collapsed;
                dot.Style = (Style)FindResource(i == hero.Index ? "DotButtonActive" : "DotButton");
            }
        }
    }

    private void ShowTrendingEmptyState()
    {
        var enabled = _services.GeneralSettings.GetBool("home_trending");
        HeroEyebrow.Text = T.Get("Home.TrendingEyebrow");
        HeroTitle.Text = T.Get("Home.TrendingEmptyTitle");
        HeroMetadata.Text = string.Empty;
        HeroSynopsis.Text = T.Get("Home.TrendingEmptyBody");
        HeroRating.Text = string.Empty;
        HeroRatingStar.Visibility = Visibility.Collapsed;
        HeroRating.Visibility = Visibility.Collapsed;
        HeroVersions.Visibility = Visibility.Collapsed;
        HeroEyebrowGroup.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        SetHeroBackdrop(null);
        SetHeroTitleLogo(null, enabled);
        _heroHasLogo = false;
        ApplyHeroTitleVisibility(enabled);
        HeroPlay.IsEnabled = false;
        HeroPlay.Visibility = Visibility.Collapsed;
        HeroTrailer.IsEnabled = false;
        HeroTrailer.Opacity = 1;
        HeroTrailer.Visibility = Visibility.Collapsed;
        HeroInfo.IsEnabled = false;
        HeroInfo.Visibility = Visibility.Collapsed;
        HeroFavorite.IsEnabled = false;
        HeroFavorite.Style = (Style)FindResource("HeroFavoriteButton");
        HeroFavorite.Visibility = Visibility.Collapsed;
        HeroDots.Visibility = Visibility.Collapsed;
        HeroEmptyAction.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Title text hides when a TMDB title logo stands in for it (hero-texto/text59).</summary>
    private void ApplyHeroTitleVisibility(bool heroEnabled)
    {
        Debug.WriteLine($"[HERO] ApplyHeroTitleVisibility enabled={heroEnabled} _heroHasLogo={_heroHasLogo}");
        HeroTitle.Visibility = heroEnabled && !_heroHasLogo ? Visibility.Visible : Visibility.Collapsed;
        HeroTitleLogo.Visibility = heroEnabled && _heroHasLogo ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Title-art logo replacing title text; reverts to text when absent or it fails to load.</summary>
    private void SetHeroTitleLogo(string? url, bool heroEnabled)
    {
        Debug.WriteLine($"[HERO] SetHeroTitleLogo url={url ?? "<null>"} enabled={heroEnabled}");
        HeroTitleLogo.Source = null;
        HeroTitleLogo.Tag = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var token = (object)url!;
        HeroTitleLogo.Tag = token;
        _ = LoadHeroTitleLogoAsync(url!, token, heroEnabled);
    }

    private async Task LoadHeroTitleLogoAsync(string url, object token, bool heroEnabled)
    {
        try
        {
            var source = await HeroImageLoader.LoadAsync(url, CancellationToken.None).ConfigureAwait(true);
            Debug.WriteLine($"[HERO] LoadHeroTitleLogo source={(source is not null ? "OK" : "NULL")} tagMatch={ReferenceEquals(HeroTitleLogo.Tag, token)}");
            if (source is not null && ReferenceEquals(HeroTitleLogo.Tag, token))
            {
                HeroTitleLogo.Source = source;
                _heroHasLogo = true;
                ApplyHeroTitleVisibility(heroEnabled);
            }
        }
        catch (OperationCanceledException)
        {
            // Hero changed; ignore.
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HERO] LoadHeroTitleLogo EXCEPTION {ex.GetType().Name}: {ex.Message}");
            // No title art; keep the plain title text.
        }
    }

    /// <summary>Full-resolution backdrop into `HeroBackdrop` (not the 256px channel-logo cache), clearing when null.</summary>
    private void SetHeroBackdrop(string? url)
    {
        Debug.WriteLine($"[HERO] SetHeroBackdrop url={url ?? "<null>"}");
        HeroBackdrop.Source = null;
        HeroBackdrop.Tag = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var token = (object)url!;
        HeroBackdrop.Tag = token;
        _ = LoadHeroBackdropAsync(url!, token);
    }

    private async Task LoadHeroBackdropAsync(string url, object token)
    {
        try
        {
            var source = await HeroImageLoader.LoadAsync(url, CancellationToken.None).ConfigureAwait(true);
            Debug.WriteLine($"[HERO] LoadHeroBackdrop source={(source is not null ? "OK" : "NULL")} tagMatch={ReferenceEquals(HeroBackdrop.Tag, token)}");
            if (source is not null && ReferenceEquals(HeroBackdrop.Tag, token))
            {
                HeroBackdrop.Source = source;
            }
        }
        catch (OperationCanceledException)
        {
            // Hero changed; ignore.
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HERO] LoadHeroBackdrop EXCEPTION {ex.GetType().Name}: {ex.Message}");
            // A failed image load simply leaves the fallback in place.
        }
    }

    private void OnHeroEmptyAction(object sender, RoutedEventArgs e)
    {
        EnsureSettingsView().OpenTmdbApi();
        Navigate(ShellView.Settings);
    }

    private void OnHeroDot(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var index) && index < _heroes.Count)
        {
            _heroIndex = index;
            ShowHero();
        }
    }

    private async void OnHeroPlay(object sender, RoutedEventArgs e)
    {
        var hero = _heroes.ElementAtOrDefault(_heroIndex);
        if (hero?.Channel is not null)
        {
            await OpenChannelAsync(hero.Channel, hero.Category);
        }
        else if (hero?.Vod is not null)
        {
            await PlayVodAsync(hero.Vod, hero.Episode, -1);
        }
    }

    private async void OnHeroTrailer(object sender, RoutedEventArgs e)
    {
        var hero = _heroes.ElementAtOrDefault(_heroIndex);
        if (hero is null || string.IsNullOrWhiteSpace(hero.TrailerUrl))
        {
            _status.Text = T.Get("Movies.NoTrailer");
            return;
        }

        try
        {
            await OpenVodPlaybackAsync(new VodPlaybackRequest(
                new ResolvedPlayback(hero.TrailerUrl, null, null),
                (hero.Vod?.Name ?? hero.Title) + " · " + T.Get("Movies.Trailer"),
                (hero.Vod?.Key.Value ?? "home") + ":trailer",
                0,
                _ => { },
                null,
                ForceInternalPlayer: true));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to launch trailer", ex);
            _status.Text = T.Get("Common.Error", ex.Message);
        }
    }

    private static HomeVodCard? GetVodCard(object sender) =>
        (sender as FrameworkElement)?.DataContext as HomeVodCard;

    private async void OnSportsTileActivated(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is HomeSportsCard card)
        {
            Navigate(ShellView.Sports);
            await _sportsView.OpenMatchAsync(card.Match);
        }
    }

    private async void OnSportsTileKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (sender as FrameworkElement)?.DataContext is HomeSportsCard card)
        {
            e.Handled = true;
            Navigate(ShellView.Sports);
            await _sportsView.OpenMatchAsync(card.Match);
        }
    }

    private async void OnVodTileActivated(object sender, MouseButtonEventArgs e) =>
        await PlayVodTileAsync(GetVodCard(sender));

    private async void OnVodTileKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await PlayVodTileAsync(GetVodCard(sender));
        }
    }

    private async Task PlayVodTileAsync(HomeVodCard? card)
    {
        if (card is null)
        {
            return;
        }

        var start = card.Tile.Episode is null
            ? card.ResumeSeconds
            : 0;
        await PlayVodAsync(card.Tile.Title, card.Tile.Episode, start);
    }

    private async Task PlayVodAsync(VodTitle title, VodEpisode? episode, long startSeconds)
    {
        try
        {
            var profileId = _services.VodLibrary.ProfileId;
            var streamUrl = episode?.StreamUrl ?? title.StreamUrl;
            var itemKey = episode is null
                ? title.Key.Value
                : title.Key.Value + ":" + episode.NativeId;
            var resume = startSeconds >= 0
                ? startSeconds
                : Math.Max(0, await _services.VodLibrary.GetResumeSecondsAsync(itemKey, profileId).ConfigureAwait(true) - 10);
            var playback = await _services.VodPlaybackResolver.ResolveAsync(
                streamUrl, isEpisode: episode is not null, episodeNumber: episode?.EpisodeNumber,
                movieId: episode is null && title.Kind == VodKind.Movie ? title.Key.NativeId : null).ConfigureAwait(true);
            await _services.VodLibrary.RecordHistoryAsync(title, profileId).ConfigureAwait(true);
            // Track memory keys on the series for episodes (Core: a whole series shares the
            // choice), on the movie itself otherwise — pin-key shape, never the stream URL.
            var trackKey = episode is null
                ? $"{title.Key.SourceId}:MOVIE:{title.Key.NativeId}"
                : $"{title.Key.SourceId}:EPISODE:{title.Key.NativeId}";
            await OpenVodPlaybackAsync(new VodPlaybackRequest(
                playback,
                episode is null ? title.Name : title.Name + " · " + episode.Name,
                itemKey,
                resume,
                snapshot => SaveVodProgress(itemKey, snapshot, profileId),
                ct => _services.VodPlaybackResolver.ResolveAsync(
                    streamUrl, ct, isEpisode: episode is not null, episodeNumber: episode?.EpisodeNumber,
                    movieId: episode is null && title.Kind == VodKind.Movie ? title.Key.NativeId : null),
                TrackKey: trackKey));
        }
        catch (Exception ex)
        {
            _status.Text = T.Get("Common.Error", ex.Message);
        }
    }

    private void SaveVodProgress(string itemKey, VodPlaybackSnapshot snapshot, long profileId)
    {
        if (snapshot.DurationMs <= 0)
        {
            return;
        }

        // Same end rule as MoviesView.SaveProgress (Core reachedEnd, not a percentage), writing to
        // the profile captured when playback started — never the profile active at save time.
        if (VodEndPolicy.ReachedEnd(snapshot.DurationMs, snapshot.PositionMs))
        {
            _ = _services.VodLibrary.ClearProgressAsync(itemKey, profileId);
        }
        else
        {
            _ = _services.VodLibrary.SaveProgressAsync(itemKey, snapshot.PositionMs, snapshot.DurationMs, profileId);
        }
    }

    private void OnHeroInfo(object sender, RoutedEventArgs e)
    {
        var hero = _heroes.ElementAtOrDefault(_heroIndex);
        if (hero is null)
        {
            return;
        }

        MessageBox.Show(
            this,
            $"{hero.Metadata}\n\n{hero.Synopsis}",
            T.Get("Home.DetailsTitle"),
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private async void OnHeroFavorite(object sender, RoutedEventArgs e)
    {
        var hero = _heroes.ElementAtOrDefault(_heroIndex);
        if (hero?.Vod is not null)
        {
            var vodFavorite = !hero.Favorite;
            await _services.VodLibrary.SetFavoriteAsync(hero.Vod, vodFavorite).ConfigureAwait(true);
            _heroes[Math.Clamp(_heroIndex, 0, _heroes.Count - 1)] = hero with { Favorite = vodFavorite };
            _status.Text = T.Get(vodFavorite ? "Home.FavoriteOn" : "Home.FavoriteOff");
            ShowHero();
            return;
        }

        if (hero?.Channel is null)
        {
            return;
        }

        var channel = hero.Channel;
        var key = WatchKey(channel);
        var favorite = !_favoriteKeys.Contains(key);
        if (favorite)
        {
            _favoriteKeys.Add(key);
        }
        else
        {
            _favoriteKeys.Remove(key);
        }

        await _services.ChannelFavorites
            .SetAsync(_services.CurrentProfile?.Id ?? 1, key, channel.Name, favorite)
            .ConfigureAwait(true);
        _status.Text = T.Get(favorite ? "Home.FavoriteOn" : "Home.FavoriteOff");
        ShowHero();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private async void OnSearchTimerTick(object? sender, EventArgs e)
    {
        _searchTimer.Stop();
        await ReloadAsync();
    }

    private async void OnImportStalkerChannels(object sender, RoutedEventArgs e)
    {
        if (await OpenSettingsAsync())
        {
            _settingsView!.OpenStalkerPortal();
        }
    }

    private async void OnClearChannels(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(
            this,
            T.Get("Main.ClearConfirm"),
            T.Get("Main.ClearTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        IsEnabled = false;
        _status.Text = T.Get("Main.Clearing");
        try
        {
            var removed = await Task.Run(() => _services.ClearChannelsAsync(CancellationToken.None));
            await ReloadAsync();

            CountText.Text = T.Get("Main.ChannelsCount", 0);
            _status.Text = T.Get("Main.RemovedChannels", removed);
        }
        catch (Exception ex)
        {
            var message = T.Get("Main.ClearFailed", ex.Message);
            AppLogger.Log(message, ex);
            _status.Text = message;
            MessageBox.Show(
                this,
                ex.Message,
                T.Get("Main.ClearErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void OnImportBackup(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = T.Get("Main.ImportBackupTitle"),
            Filter = T.Get("Main.BackupFilter"),
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        IsEnabled = false;
        _status.Text = T.Get("Main.ReadingBackup");
        try
        {
            var format = await _services.ProbeBackupAsync(dialog.FileName);
            string? password = null;
            if (format == BackupFormat.EncryptedContainer)
            {
                var prompt = new BackupPasswordWindow(
                    requirePassword: true, allowNoPassword: false) { Owner = this };
                if (prompt.ShowDialog() != true)
                {
                    return;
                }

                password = prompt.EffectivePassword;
            }

            var preview = await Task.Run(
                () => _services.PreviewBackupAsync(dialog.FileName, password, ct: CancellationToken.None));
            if (preview.Total == 0)
            {
                _status.Text = T.Get("Main.BackupImportNoChanges");
                return;
            }

            var previewWindow = new BackupPreviewWindow(preview) { Owner = this };
            if (previewWindow.ShowDialog() != true)
            {
                return;
            }

            var result = await Task.Run(
                () => _services.ImportBackupAsync(
                    dialog.FileName, password, previewWindow.Policy, CancellationToken.None));

            _status.Text = T.Get(
                "Main.BackupImported",
                result.Facts,
                result.Assets,
                result.Format);
            MessageBox.Show(
                this,
                T.Get("Main.BackupImportedBody", result.Facts, result.Assets),
                T.Get("Main.BackupTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            var message = T.Get("Main.BackupImportFailed", ex.Message);
            AppLogger.Log(message, ex);
            _status.Text = message;
            MessageBox.Show(
                this,
                ex.Message,
                T.Get("Main.BackupErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void OnExportBackup(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = T.Get("Main.ExportBackupTitle"),
            Filter = T.Get("Main.BackupExportFilter"),
            FileName = $"owntv-{DateTime.UtcNow:yyyyMMdd-HHmm}.own"
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var prompt = new BackupPasswordWindow(
            requirePassword: false, allowNoPassword: true) { Owner = this };
        if (prompt.ShowDialog() != true)
        {
            return;
        }

        IsEnabled = false;
        _status.Text = T.Get("Main.ExportingBackup");
        try
        {
            await Task.Run(() => _services.ExportBackupAsync(
                dialog.FileName, prompt.EffectivePassword, CancellationToken.None));
            _status.Text = T.Get("Main.BackupExported", dialog.FileName);
        }
        catch (Exception ex)
        {
            var message = T.Get("Main.BackupExportFailed", ex.Message);
            AppLogger.Log(message, ex);
            _status.Text = message;
            MessageBox.Show(
                this,
                ex.Message,
                T.Get("Main.BackupErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void OnChannelActivated(object sender, MouseButtonEventArgs e)
    {
        if (CatalogTree.SelectedItem is not ChannelNode item)
        {
            return;
        }

        await OpenChannelAsync(item.Channel, item.Category);
    }

    // Keep-watching cards need rounded child clipping: WPF ClipToBounds only clips to a rectangle.
    private const double KeepWatchingCornerRadius = 10.67;

    private void OnKeepWatchingCardSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not FrameworkElement element || e.NewSize.Width <= 0 || e.NewSize.Height <= 0)
        {
            return;
        }

        element.Clip = new RectangleGeometry(
            new Rect(0, 0, e.NewSize.Width, e.NewSize.Height),
            KeepWatchingCornerRadius,
            KeepWatchingCornerRadius);
    }

    private async void OnRecentActivated(object sender, MouseButtonEventArgs e)
    {
        switch (RecentList.SelectedItem)
        {
            case RecentChannel item:
                await OpenChannelAsync(item.Channel, item.Category);
                break;
            case HomeVodCard vod:
                await PlayVodTileAsync(vod);
                break;
        }
    }

    private async Task OpenChannelAsync(Channel channel, string? category)
    {
        try
        {
            var playback = await Task.Run(
                () => _services.PlaybackResolver.ResolveAsync(channel, CancellationToken.None));
            _currentChannel = channel;
            await _services.RecordWatchAsync(channel, category, CancellationToken.None);
            await RefreshHomeAsync(CancellationToken.None);

            await ShowPlayerAsync(
                playback,
                $"{channel.Name} · {category}",
                channel.LogoUrl,
                channel,
                ct => _services.PlaybackResolver.ResolveAsync(channel, ct));
        }
        catch (Exception ex)
        {
            var message = T.Get("Main.ResolveFailed", ex.Message);
            AppLogger.Log(message, ex);
            _status.Text = message;
            MessageBox.Show(
                this,
                ex.Message,
                T.Get("Main.PlaybackErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private async Task ShowPlayerAsync(
        ResolvedPlayback playback,
        string title,
        string? logoUrl,
        Channel? channel,
        Func<CancellationToken, Task<ResolvedPlayback>>? refresh)
    {
        if (!_playerView.IsActive)
        {
            _returnView = _view;
        }

        ApplyShellVisibility(playerActive: true);
        ProgressToast.Visibility = Visibility.Collapsed;
        await _playerView.PlayAsync(playback, title, logoUrl, channel, refresh);
    }

    private async void OnGuideCatchup(object? sender, (string Url, string Title) request)
    {
        _currentChannel = null;
        await ShowPlayerAsync(new ResolvedPlayback(request.Url, null, null), request.Title, null, null, null);
    }

    private void OnGuideChannelRequested(object? sender, Channel channel) =>
        _ = OpenChannelAsync(channel, GetCategory(channel));

    private void OnPlayerBack(object? sender, EventArgs e)
    {
        if (!_navigatingFromPlayer)
        {
            Navigate(_returnView);
        }
    }

    private Channel? FindChannelNeighbour(int direction)
    {
        if (_currentChannel is null || _channels.Count == 0)
        {
            return null;
        }

        var key = WatchKey(_currentChannel);
        var index = _channels.FindIndex(node => string.Equals(WatchKey(node.Channel), key, StringComparison.Ordinal));
        var target = index < 0 ? -1 : index + direction;
        return target >= 0 && target < _channels.Count ? _channels[target].Channel : null;
    }

    private string? GetCategory(Channel channel) =>
        _channelsByKey.GetValueOrDefault(WatchKey(channel))?.Category;

    // RecentList wheel is handled by OnHomeRowMouseWheel.

    private void OnHomeRowMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || sender is not DependencyObject row)
        {
            return;
        }

        // Vertical page scrolling must work over rows too; only the sidebar is excluded.
        // Shift+wheel scrolls the row horizontally; a plain wheel scrolls the page.
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            ScrollRow(row, e);
            return;
        }

        // Nested row ScrollViewers must not swallow the wheel; forward it to the page.
        var page = HomeScroll;
        var target = page.VerticalOffset - e.Delta;
        page.ScrollToVerticalOffset(Math.Clamp(target, 0, page.ScrollableHeight));
        e.Handled = true;
    }

    private void ScrollRow(DependencyObject row, MouseWheelEventArgs e)
    {
        var scroll = FindVisualChild<ScrollViewer>(row);
        if (scroll is null || e.Delta == 0)
        {
            return;
        }

        // Each notch moves exactly one card; pixel scroll units keep the offset in pixels.
        var step = RowCardStep(row);
        var direction = e.Delta < 0 ? 1 : -1;
        var target = scroll.HorizontalOffset + direction * step;
        scroll.ScrollToHorizontalOffset(Math.Clamp(target, 0, scroll.ScrollableWidth));
        e.Handled = true;
    }

    private double RowCardStep(DependencyObject row)
    {
        var panel = FindVisualChild<VirtualizingStackPanel>(row);
        if (panel is not null)
        {
            foreach (var child in panel.Children)
            {
                if (child is ListBoxItem item && item.DesiredSize.Width > 0)
                {
                    return item.DesiredSize.Width;
                }
            }
        }

        // Card width (0.11875) plus its right margin (0.00625) in MainWindow.xaml.
        return _shellMetrics.Width * 0.125;
    }

    private void OnPlaylistPillClick(object sender, RoutedEventArgs e) => Navigate(ShellView.More);

    /// <summary>hero-imagem starts at 0.85 and fades to 0 over 400 vertical px of page scroll.</summary>
    private const double HeroImageBaseOpacity = 0.85;
    private const double HeroImageFadeScrollPx = 400;

    private void OnHomeScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroll)
        {
            return;
        }

        // VerticalOffset is shell DIP; the fade distance is 400 *rendered* px.
        var renderedScale = _shellMetrics.Width > 0 && WindowRoot.ActualWidth > 0
            ? WindowRoot.ActualWidth / _shellMetrics.Width
            : 1.35;
        var scrolled = scroll.VerticalOffset * renderedScale;
        HeroImage.Opacity = HeroImageBaseOpacity * Math.Clamp(1.0 - scrolled / HeroImageFadeScrollPx, 0.0, 1.0);
    }

    private void OnRecentKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Home or Key.End))
        {
            return;
        }

        var count = RecentList.Items.Count;
        if (count == 0)
        {
            return;
        }

        var index = e.Key == Key.Home ? 0 : count - 1;
        RecentList.SelectedIndex = index;
        RecentList.ScrollIntoView(RecentList.Items[index]);
        e.Handled = true;
    }

    private static TChild? FindVisualChild<TChild>(DependencyObject parent) where TChild : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is TChild typed)
            {
                return typed;
            }

            var nested = FindVisualChild<TChild>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private void OnCheckUpdates(object sender, RoutedEventArgs e) =>
        new UpdateWindow(_services) { Owner = this }.Show();

    private void OnAbout(object sender, RoutedEventArgs e) =>
        MessageBox.Show(
            this,
            T.Get("Main.AboutBody", _services.CurrentVersion),
            T.Get("Main.AboutTitle"),
            MessageBoxButton.OK,
            MessageBoxImage.Information);

    private void OnPairDevice(object sender, RoutedEventArgs e) =>
        new PairDeviceWindow(_services) { Owner = this }.Show();

    private void OnManageDevices(object sender, RoutedEventArgs e) =>
        new SyncDevicesWindow(_services) { Owner = this }.Show();

    private async void OnSyncNow(object sender, RoutedEventArgs e)
    {
        _status.Text = T.Get("Main.Syncing");
        try
        {
            var report = await _services.RunSyncAsync();
            _status.Text = report.Success
                ? T.Get("Main.SyncResult", report.AppliedChanges, report.Conflicts)
                : T.Get("Main.SyncFailed", report.Error ?? T.Get("Common.UnknownError"));
        }
        catch (Exception ex)
        {
            _status.Text = T.Get("Main.SyncFailed", ex.Message);
        }
    }

    private async void OnToggleAutoSync(object sender, RoutedEventArgs e)
    {
        try
        {
            var enabled = await _services.SetAutoSyncAsync(AutoSyncMenu.IsChecked);
            _status.Text = enabled
                ? T.Get("Main.AutoSyncOn")
                : T.Get("Main.AutoSyncOff");
        }
        catch (Exception ex)
        {
            _status.Text = T.Get("Main.AutoSyncFailed", ex.Message);
        }
    }

    private void OnExit(object sender, RoutedEventArgs e) =>
        System.Windows.Application.Current.Shutdown();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_playerView.IsActive)
        {
            _playerView.HandleKeyDown(e);
            if (e.Handled)
            {
                return;
            }
        }

        if (e.Key == Key.Escape && _view == ShellView.MoreLeaf)
        {
            Navigate(ShellView.More);
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            _ = ReloadAsync();
            e.Handled = true;
        }
        else if (e.KeyboardDevice.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.D1: Navigate(ShellView.Home); e.Handled = true; break;
                case Key.D2: OnNavigateLive(this, new RoutedEventArgs()); e.Handled = true; break;
                case Key.D3: Navigate(ShellView.Guide); e.Handled = true; break;
                case Key.D4: _ = OpenSettingsAsync(); e.Handled = true; break;
                case Key.F: Navigate(ShellView.Search); e.Handled = true; break;
            }
        }

        base.OnKeyDown(e);
    }

    private void OnClosing(object? sender, CancelEventArgs e) => _playerView.Suspend();

    private void OnCatalogChanged(object? sender, EventArgs e) => OnUiThread(() => _ = ReloadAsync());

    private void OnLanguageChanged(object? sender, EventArgs e) =>
        OnUiThread(() =>
        {
            if (IsLoaded)
            {
                _ = ReloadAsync();
            }
        });

    private void OnClosed(object? sender, EventArgs e)
    {
        // Terminal state first: any asynchronous continuation resuming after this point
        // (favorite toggle, profile change, status) sees _isClosed and stays silent.
        _isClosed = true;
        // Step 11B.7E test-only observation: strict no-op unless the profile-switch gate
        // is enabled on this process; never waits, releases or alters shutdown ordering.
        ProfileSwitchTestGate.RecordShutdownObserved();
        try
        {
            _lifetimeCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed by a repeated close path; cancellation is best-effort.
        }

        _lifetimeCts?.Dispose();
        _lifetimeCts = null;

        // AdaptiveShell subscriptions made in the constructor must be released here,
        // otherwise the shell (and this window through the delegates) stays reachable.
        AdaptiveShellHost.NavigationRequested -= OnAdaptiveNavigationRequested;
        AdaptiveShellHost.PlaylistClicked -= OnAdaptivePlaylistClicked;
        AdaptiveShellHost.CastClicked -= OnAdaptiveTopBarUnsupported;
        AdaptiveShellHost.PlaylistPickerClicked -= OnAdaptivePlaylistPickerClicked;
        AdaptiveShellHost.NotificationsClicked -= OnAdaptiveTopBarUnsupported;
        AdaptiveShellHost.MoreClicked -= OnAdaptiveMoreClicked;
        if (_adaptiveUnavailableView is not null)
        {
            _adaptiveUnavailableView.GoHomeRequested -= OnAdaptiveUnavailableGoHomeRequested;
        }
        T.LanguageChanged -= OnLanguageChanged;
        _services.CatalogChanged -= OnCatalogChanged;
        _services.ProgressChanged -= OnProgressChanged;
        _services.UiPreferencesChanged -= OnUiPreferencesChanged;
        _services.GeneralSettingsChanged -= OnGeneralSettingsChanged;
        _services.ProfilesChanged -= OnProfilesChanged;
        _services.SportsNotifier.Alerted -= OnSportsAlert;
        _sportsHomeDemand.Dispose();
        _ = _sportsView.CloseAsync();
        _guideView.CatchupRequested -= OnGuideCatchup;
        _guideView.ChannelRequested -= OnGuideChannelRequested;
        _playerView.Dispose();
        _clockTimer.Stop();
        _searchTimer.Stop();
        _statusTimer.Stop();
        _reload?.Cancel();
        _reload?.Dispose();
        _reload = null;

        // AdaptiveShell Home integration: cancel and dispose home load resources
        var homeLoadTask = _homeLoadCoordinator?.CurrentTask;
        _homeLoadCoordinator?.Shutdown();

        // Fire-and-forget async cleanup (mirrors RealHomeIntegrationWindow.DisposeServicesAsync pattern)
        _ = CleanupHomeLoadAsync(homeLoadTask);
    }

    /// <summary>
    /// Waits for the in-flight home load to observe cancellation, avoiding unobserved exceptions.
    /// Called from OnClosed as fire-and-forget since event handlers cannot be async.
    /// </summary>
    private async Task CleanupHomeLoadAsync(Task? loadTask)
    {
        try
        {
            if (loadTask is not null)
            {
                await loadTask.ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore exceptions during shutdown - the load task routes its own errors
        }

        // Step 11B.7C test-only observation: strict no-op unless the harness enabled the
        // gate shutdown mode on this process; never throws, never alters shutdown ordering.
        HomeLoadTestGate.RecordCleanupCompleted(loadTask?.Status);
    }
}
