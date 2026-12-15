using System.Windows;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Desktop.App.Theming;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Isolated, opt-in integration host (<c>--real-home-integration</c>) that shows the approved
/// <see cref="AdaptiveShell"/> + <see cref="HomeView"/> fed with REAL OwnTV.Windows data instead
/// of the deterministic mock data of <see cref="AdaptiveShellPreviewWindow"/> (which is unchanged).
/// This window owns its <see cref="AppServices"/> instance: trending tiles and library rows are
/// loaded concurrently, mapped with the pure <see cref="HomePresentationMapper"/> and assigned to
/// <see cref="HomeView.Heroes"/> / <see cref="HomeView.ContentRows"/>; artwork keeps resolving
/// through the existing HeroImageLoader / VodArtwork infrastructure inside <see cref="HomeView"/>.
/// Navigation and top-bar/home actions remain mock no-ops — this host plays nothing and does not
/// navigate; production MainWindow, PlayerView, MpvHost and all services/persistence are untouched
/// (AppServices is only consumed read-only for Home data, then disposed with the window).
/// </summary>
public partial class RealHomeIntegrationWindow : Window
{
    /// <summary>Identifies the <see cref="ActiveNavigationItem"/> dependency property.</summary>
    public static readonly DependencyProperty ActiveNavigationItemProperty = DependencyProperty.Register(
        nameof(ActiveNavigationItem),
        typeof(NavigationItem),
        typeof(RealHomeIntegrationWindow),
        new FrameworkPropertyMetadata(NavigationItem.Home));

    /// <summary>Identifies the <see cref="PlaylistTitle"/> dependency property.</summary>
    public static readonly DependencyProperty PlaylistTitleProperty = DependencyProperty.Register(
        nameof(PlaylistTitle),
        typeof(string),
        typeof(RealHomeIntegrationWindow),
        new FrameworkPropertyMetadata("Wicker [PT]"));

    /// <summary>Mock active destination bound to the shell rail (selection only, no navigation).</summary>
    public NavigationItem ActiveNavigationItem
    {
        get => (NavigationItem)GetValue(ActiveNavigationItemProperty);
        set => SetValue(ActiveNavigationItemProperty, value);
    }

    /// <summary>Playlist pill title placeholder (top-bar chrome stays mock in this experiment).</summary>
    public string? PlaylistTitle
    {
        get => (string?)GetValue(PlaylistTitleProperty);
        set => SetValue(PlaylistTitleProperty, value);
    }

    // The HomeView lives in the AdaptiveShell content scope, so it cannot be named from this
    // window's XAML (MC3093); resolve it from the shell content like AdaptiveShellPreviewWindow.
    private HomeView HomeViewHost => (HomeView)AdaptiveShellHost.Content!;

    private AppServices? _services;
    private CancellationTokenSource? _loadCts;
    private Task? _loadTask;
    private int _loadGeneration;
    private bool _loadStarted;
    private bool _disposed;
    private bool _servicesDisposeStarted;
    private string? _databasePath;

    public RealHomeIntegrationWindow()
    {
        InitializeComponent();

        // Home actions (Play/Trailer/Versions/Details/Favorite, card select) are intentionally
        // not connected: this isolated host displays real data but owns no playback or navigation.
        HomeViewHost.HeroActionRequested += OnHomeHeroActionRequested;
        HomeViewHost.ContentActionRequested += OnHomeContentActionRequested;

        Loaded += OnLoaded;
        Closed += OnClosed;
        // Same width forwarding as AdaptiveShellPreviewWindow: HomeView's breakpoints
        // (Trailer label, wide-only detail pane) are driven by the host window DIP width.
        SizeChanged += (_, _) => HomeViewHost.UpdateResponsiveLayout(ActualWidth);
    }

    /// <summary>
    /// Creates a RealHomeIntegrationWindow that uses the specified database file.
    /// For off-screen capture with a test database, use this factory method.
    /// </summary>
    public static async Task<RealHomeIntegrationWindow> CreateAsync(string databasePath, double widthDip, double heightDip, CancellationToken ct = default)
    {
        var window = new RealHomeIntegrationWindow
        {
            Width = widthDip,
            Height = heightDip,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
        };
        
        window._databasePath = databasePath;
        
        // Initialize services with the test database
        await window.InitializeAsync(ct).ConfigureAwait(true);
        
        return window;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // For normal interactive use (--real-home-integration), load starts here
        if (string.IsNullOrEmpty(_databasePath))
        {
            EnsureLoadStarted();
        }
        HomeViewHost.UpdateResponsiveLayout(ActualWidth);
    }

    private void EnsureLoadStarted()
    {
        if (_loadStarted || _disposed)
        {
            return;
        }

        _loadStarted = true;
        _loadTask = InitializeAsync();
    }

    /// <summary>
    /// Creates the production services once, applies the real theme, subscribes to profile/theme
    /// changes and starts the first Home load. Runs on the UI thread (WPF dispatcher context is
    /// preserved across awaits) so HomeView dependency properties are only set on their owner thread.
    /// </summary>
    private async Task InitializeAsync(CancellationToken ct = default)
    {
        SetLoading();

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loadCts = cts;
        var generation = ++_loadGeneration;

        try
        {
            var services = string.IsNullOrEmpty(_databasePath)
                ? await AppServices.CreateAsync(cts.Token).ConfigureAwait(true)
                : await AppServices.CreateAsync(_databasePath, cts.Token).ConfigureAwait(true);
            _services = services;

            if (_disposed || cts.IsCancellationRequested)
            {
                // The window closed while services were being created (Closed may have run while
                // _services was still null), so dispose the just-created instance here.
                _services = null;
                await DisposeServicesOnceAsync(services);
                return;
            }

            UiThemeService.Apply(services.GeneralSettings);
            services.ProfilesChanged += OnProfilesChanged;
            services.GeneralSettingsChanged += OnGeneralSettingsChanged;

            BeginLoad();
        }
        catch (OperationCanceledException)
        {
            // Expected when the window is closed (or a reload supersedes this) during startup.
        }
        catch (Exception ex)
        {
            if (!_disposed && generation == _loadGeneration)
            {
                SetError($"Failed to initialize: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// (Re)starts a Home load: cancels and replaces the previous load token and bumps the
    /// generation so a superseded load can never overwrite newer results when it completes late.
    /// </summary>
    private void BeginLoad()
    {
        if (_services is null || _disposed)
        {
            return;
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var generation = ++_loadGeneration;
        _loadTask = LoadHomeDataAsync(cts.Token, generation);
    }

    private async Task LoadHomeDataAsync(CancellationToken ct, int generation)
    {
        var services = _services;
        if (services is null || _disposed || ct.IsCancellationRequested)
        {
            return;
        }

        SetLoading();

        try
        {
            // Profile/kids scope is read at load start (AppServices keeps VodLibrary.ProfileId /
            // KidsOnly in sync with the current profile before raising ProfilesChanged).
            var profileId = services.VodLibrary.ProfileId;
            var kidsOnly = services.VodLibrary.KidsOnly;

            var trendingTask = services.Trending.HomeAsync(profileId, kidsOnly, ct);
            var libraryTask = services.HomeLibrary.BuildAsync(profileId, 8, kidsOnly, ct);

            await Task.WhenAll(trendingTask, libraryTask);

            if (_disposed || ct.IsCancellationRequested || generation != _loadGeneration)
            {
                return;
            }

            var trending = await trendingTask;
            var library = await libraryTask;

            var heroes = trending
                .Select((tile, index) => HomePresentationMapper.ToHeroItem(tile, index))
                .ToArray();

            HomeViewHost.Heroes = heroes;
            HomeViewHost.ContentRows = HomePresentationMapper.ToContentRows(library);
            HomeViewHost.ErrorMessage = null;
            HomeViewHost.HeroLoadingState = HomeLoadingState.Loaded;
            HomeViewHost.RowsLoadingState = HomeLoadingState.Loaded;

            // Heroes DP change already resets the carousel to the first item; set explicitly
            // (guarded) so a reload always starts from the first hero, like production Home.
            if (heroes.Length > 0)
            {
                HomeViewHost.ActiveHeroIndex = 0;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on close/reload; the superseding load (or Closed) owns the UI state now.
        }
        catch (Exception ex)
        {
            if (_disposed || ct.IsCancellationRequested || generation != _loadGeneration)
            {
                return;
            }

            SetError(ex.Message);
        }
    }

    private void SetLoading()
    {
        HomeViewHost.HeroLoadingState = HomeLoadingState.Loading;
        HomeViewHost.RowsLoadingState = HomeLoadingState.Loading;
        HomeViewHost.ErrorMessage = null;
    }

    private void SetError(string message)
    {
        HomeViewHost.ErrorMessage = message;
        HomeViewHost.HeroLoadingState = HomeLoadingState.Error;
        HomeViewHost.RowsLoadingState = HomeLoadingState.Error;
    }

    private void OnProfilesChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => OnProfilesChanged(sender, e));
            return;
        }

        // AppServices.ProfilesChanged fires after VodLibrary.ProfileId/KidsOnly were updated,
        // so a fresh load reads the new profile scope.
        BeginLoad();
    }

    private void OnGeneralSettingsChanged(object? sender, GeneralSettings settings) =>
        UiThemeService.Apply(settings);

    private void OnClosed(object? sender, EventArgs e)
    {
        _disposed = true;
        _loadGeneration++;
        HomeViewHost.StopHeroAutoAdvance();

        var services = _services;
        _services = null;
        if (services is not null)
        {
            services.ProfilesChanged -= OnProfilesChanged;
            services.GeneralSettingsChanged -= OnGeneralSettingsChanged;
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        if (services is not null)
        {
            _ = DisposeServicesAsync(services);
        }
    }

    /// <summary>
    /// Waits for the in-flight load to observe cancellation before disposing the services it may
    /// still be reading, then disposes them exactly once (the initialize-after-close path in
    /// <see cref="InitializeAsync"/> shares the same guard).
    /// </summary>
    private async Task DisposeServicesAsync(AppServices services)
    {
        try
        {
            if (_loadTask is { } loadTask)
            {
                await loadTask.ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // The load routes its own errors to HomeView/cancellation; disposal must still proceed.
        }

        await DisposeServicesOnceAsync(services);
    }

    private async Task DisposeServicesOnceAsync(AppServices services)
    {
        if (_servicesDisposeStarted)
        {
            return;
        }

        _servicesDisposeStarted = true;
        try
        {
            await services.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Log("RealHomeIntegrationWindow: service disposal failed", ex);
        }
    }

    // Navigation/top-bar/home actions are mock-only in this isolated host: the handlers record
    // no state and connect no playback or navigation services (mirrors the preview window).
    private void OnNavigationRequested(object? sender, NavigationItem item) =>
        ActiveNavigationItem = item;

    private void OnHomeHeroActionRequested(object? sender, HomeHeroActionEventArgs e) { }
    private void OnHomeContentActionRequested(object? sender, HomeContentActionEventArgs e) { }
    private void OnTopBarPlaylistClicked(object? sender, EventArgs e) { }
    private void OnTopBarCastClicked(object? sender, EventArgs e) { }
    private void OnTopBarPlaylistPickerClicked(object? sender, EventArgs e) { }
    private void OnTopBarNotificationsClicked(object? sender, EventArgs e) { }
    private void OnTopBarMoreClicked(object? sender, EventArgs e) { }

    /// <summary>Diagnostic for tests/capture: the currently shown hero item (delegates to <see cref="HomeView"/>).</summary>
    internal int HeroIndex => HomeViewHost.HeroIndex;

    /// <summary>
    /// The current initialization/load task, so an off-screen capture or test can await real data
    /// deterministically instead of polling HomeView states. Null until the load has started.
    /// </summary>
    internal Task? DataLoadTask => _loadTask;

    /// <summary>
    /// Off-screen capture hook (mirrors <see cref="AdaptiveShellPreviewWindow"/>): starts the real
    /// data load if <see cref="Loaded"/> never fired (the window is never shown in capture), loads
    /// artwork and applies the responsive layout for an explicit DIP width via <see cref="HomeView"/>.
    /// </summary>
    internal void PrepareForOffScreenCapture(double widthDip) => PrepareForOffScreenCapture(widthDip, 0);

    internal void PrepareForOffScreenCapture(double widthDip, int heroIndex)
    {
        EnsureLoadStarted();
        HomeViewHost.PrepareForOffScreenCapture(widthDip, heroIndex);
    }
}
