using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using OwnTV.Application;
using OwnTV.Application.Ports;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Playback;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Interop;
using OwnTV.Desktop.App.Localization;
using OwnTV.Player.Mpv;
using EpgGuideRequest = OwnTV.Core.Ports.GuideWindow;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>In-window player. The video fills the host window; the overlay is a transparent popup
/// placed exactly over it so WPF controls stay composited above the mpv HWND.</summary>
public partial class PlayerView : UserControl
{
    // Mobile CONTROLS_TIMEOUT_MS = 3_000 (PlayerScreen.kt:99).
    private static readonly TimeSpan OverlayIdleDelay = TimeSpan.FromSeconds(3);
    private const long AutoReloadMinIntervalMs = 3000;
    private const int WhMouseLl = 14;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonDown = 0x0204;
    private const int WmMouseWheel = 0x020A;
    private const int GwlStyle = -16;
    private const int WsCaption = 0x00C00000;
    private const int WsThickFrame = 0x00040000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const uint FrameChangedFlags = SwpNoSize | SwpNoMove | SwpNoZOrder |
                                           SwpNoActivate | SwpFrameChanged | SwpShowWindow;

    private readonly AppServices _services;
    private readonly MpvPlayer _player;
    private readonly MpvHost _host;
    private readonly IDisposable _subscription;
    private readonly DispatcherTimer _idleTimer = new();
    private readonly DispatcherTimer _startTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly ShellMetrics _metrics;
    private NativeMethods.LowLevelMouseProc? _mouseProc;
    private IntPtr _mouseHook;
    private Window? _hostWindow;
    private ResolvedPlayback _playback = new(string.Empty, null, null);
    private Channel? _channel;
    private string _title = string.Empty;
    private string? _logoUrl;
    private Func<CancellationToken, Task<ResolvedPlayback>>? _refresh;
    private CancellationTokenSource? _epgLoad;
    private PlaybackState _state = new(false, false, TimeSpan.Zero, TimeSpan.Zero, 0, 0, null);
    private string? _reportedError;
    private bool _hostReady;
    private long _lastOverlayWakeTicks;
    private bool _windowDragActive;
    private NativeMethods.POINT _windowDragOrigin;
    private NativeMethods.POINT _windowDragLast;
    private NativeMethods.RECT _windowDragRect;
    private bool _fullscreen;
    private int _previousWindowStyle;
    private WindowState _previousWindowState;
    private bool _loadedWired;
    private bool _active;
    private bool _started;
    private bool _starting;
    private bool _stopped;
    private bool _paused;
    private bool _userPaused;
    private long _lastAutoReloadTicks;
    private long? _handledStallSince;
    private readonly LiveReconnectPolicy _reconnectPolicy = new();
    private bool _reconnecting;
    private bool _needsFresh;
    private bool _muted;
    private bool _subtitles = true;
    private bool _vodMode;
    private bool _forceInternalPlayer;
    private string? _vodItemKey;
    private long _vodStartSeconds;
    private Action<VodPlaybackSnapshot>? _vodProgress;
    private Func<CancellationToken, Task<bool>>? _vodNext;
    private long _pausedAtTicks;
    private int _vodMidStreamReloads;
    private long _vodMidStreamReloadAtMs;
    private int _playbackGeneration;
    private long _lastVodReportTicks;
    private bool _timelineDragging;
    private long _scrubTargetSeconds;
    private long _lastScrubSeekTicks;
    private bool _resumeAfterScrub;
    private bool _favorite;
    private string _aspect = "fit";
    private double _videoWidth;
    private double _videoHeight;
    private GeneralSettings _playerGeneral = new();
    private PlayerSettings _playerSettings = PlayerSettings.Default;
    private double _speed = PlaybackSpeed.Default;
    private IReadOnlyList<SkipSegment> _skipSegments = Array.Empty<SkipSegment>();
    private int _timeshiftOffsetSeconds;
    private bool _isCatchupArchive;
    private int _seekStep = 10;
    private int _volumeStep = 5;
    private int _volume = 100;
    private int _brightness = 50;
    private bool _gestures = true;
    private bool _pauseSeek;
    private bool _autoplay = true;
    private bool _resume = true;
    private bool _persistChoices = true;
    private string _subtitleTrack = "auto";
    private bool _reconnectNoticeActive;
    private bool _loadingAudioTracks;
    private string? _vodTrackKey;
    private string? _trackPrefsKey;
    private long _trackPrefsProfileId = 1;
    private IReadOnlyList<AudioTrackInfo> _audioTracks = Array.Empty<AudioTrackInfo>();
    private IReadOnlyList<SubtitleTrackInfoPort> _subtitleTracks = Array.Empty<SubtitleTrackInfoPort>();
    private int _subtitleDelayMs;
    private bool _loadingSubtitleTracks;
    private readonly DispatcherTimer _hintTimer = new();

    public PlayerView(AppServices services)
    {
        _services = services;
        _trackPrefsProfileId = services.CurrentProfile?.Id ?? 1;
        _player = new MpvPlayer(new PlayerDiagnostics(), services.ProviderLessons);
        InitializeComponent();
        Visibility = Visibility.Collapsed;
        _metrics = (ShellMetrics)FindResource("PlayerMetrics");
        _hintTimer.Interval = TimeSpan.FromSeconds(1.4);
        _hintTimer.Tick += (_, _) => GestureFeedback.Visibility = Visibility.Collapsed;
        ReadPlayerSettings();
        _services.GeneralSettingsChanged += OnGeneralSettingsChanged;

        _host = new MpvHost(_player);
        _host.HostCreated += OnHostCreated;
        PlayerOverlay.Opened += OnOverlayOpened;
        VideoHost.Child = _host;
        _subscription = _player.State.Subscribe(OnPlaybackState);

        _idleTimer.Interval = OverlayIdleDelay;
        _idleTimer.Tick += (_, _) => HideOverlayIfIdle();
        _startTimer.Tick += (_, _) => TryStartPlayback();

        _mouseProc = OnMouseActivity;
        _mouseHook = NativeMethods.SetWindowsHookEx(
            WhMouseLl,
            _mouseProc,
            NativeMethods.GetModuleHandle(null),
            0);

        Loaded += OnLoaded;
        SizeChanged += OnSizeChanged;
        T.LanguageChanged += OnLanguageChanged;
        SelectAspect("fit");
        UpdateFullscreenButton();
    }

    public bool IsActive => _active;

    public event EventHandler? BackRequested;

    /// <summary>Finds the neighbour channel for the transport Previous/Next buttons.</summary>
    public Func<int, Channel?>? ChannelNeighbour { get; set; }

    /// <summary>Opens a channel selected with the transport Previous/Next buttons.</summary>
    public Action<Channel>? ChannelRequested { get; set; }

    public Func<Channel, bool>? IsFavorite { get; set; }

    public Action<Channel, bool>? FavoriteChanged { get; set; }

    private static TranslationSource T => TranslationSource.Instance;

    public Task PlayAsync(
        ResolvedPlayback playback,
        string title,
        string? logoUrl,
        Channel? channel,
        Func<CancellationToken, Task<ResolvedPlayback>>? refresh) =>
        PlayCoreAsync(playback, title, logoUrl, channel, refresh, null, 0, null);

    /// <summary>Opens a movie/episode at its saved position and reports progress back to the library.</summary>
    public Task PlayVodAsync(
        ResolvedPlayback playback,
        string title,
        string itemKey,
        long startSeconds,
        Action<VodPlaybackSnapshot> progress,
        Func<CancellationToken, Task<ResolvedPlayback>>? refresh = null,
        Func<CancellationToken, Task<bool>>? next = null,
        bool forceInternalPlayer = false,
        string? trackKey = null) =>
        PlayCoreAsync(playback, title, null, null, refresh, itemKey, startSeconds, progress, next, forceInternalPlayer, trackKey);

    private async Task PlayCoreAsync(
        ResolvedPlayback playback,
        string title,
        string? logoUrl,
        Channel? channel,
        Func<CancellationToken, Task<ResolvedPlayback>>? refresh,
        string? vodItemKey,
        long vodStartSeconds,
        Action<VodPlaybackSnapshot>? vodProgress,
        Func<CancellationToken, Task<bool>>? vodNext = null,
        bool forceInternalPlayer = false,
        string? vodTrackKey = null)
    {
        _epgLoad?.Cancel();
        _epgLoad = new CancellationTokenSource();
        _playbackGeneration++;

        _playback = playback;
        _title = title;
        _logoUrl = logoUrl;
        _channel = channel;
        _refresh = refresh;
        _vodMode = vodItemKey is not null;
        _vodItemKey = vodItemKey;
        _vodTrackKey = vodTrackKey;
        _trackPrefsKey = null;
        _audioTracks = Array.Empty<AudioTrackInfo>();
        _subtitleTracks = Array.Empty<SubtitleTrackInfoPort>();
        _vodStartSeconds = Math.Max(0, vodStartSeconds);
        _vodProgress = vodProgress;
        _vodNext = vodNext;
        _pausedAtTicks = 0;
        _vodMidStreamReloads = 0;
        _vodMidStreamReloadAtMs = 0;
        _forceInternalPlayer = forceInternalPlayer;
        _lastVodReportTicks = 0;
        _timelineDragging = false;
        _lastScrubSeekTicks = 0;
        _resumeAfterScrub = false;
        _needsFresh = false;
        _stopped = false;
        _reportedError = null;
        _started = false;
        _userPaused = false;
        _lastAutoReloadTicks = 0;
        _handledStallSince = null;
        _reconnectPolicy.Reset();
        _reconnecting = false;
        _timeshiftOffsetSeconds = 0;
        _isCatchupArchive = false;
        _skipSegments = Array.Empty<SkipSegment>();
        UpdateSkipButton();
        SetReconnecting(false);

        ApplyMetadata();
        _active = true;
        Visibility = Visibility.Visible;
        UpdateLayout();
        _host.SetVisible(true);
        PlayerOverlay.IsOpen = true;
        UpdateMetrics();
        ShowOverlay();
        _ = Dispatcher.BeginInvoke(PositionOverlay);
        _ = Dispatcher.BeginInvoke(RefreshOverlayLayout);
        LoadEpgAsync(_epgLoad.Token).FireAndForget();
        _startTimer.Start();

        if (_hostReady && IsHostSized())
        {
            await StartPlaybackAsync();
        }
        else
        {
            TryStartPlayback();
        }
    }

    private bool IsHostSized() =>
        VideoHost.ActualWidth > 16 && VideoHost.ActualHeight > 16 && _host.HasClientArea;

    private void TryStartPlayback()
    {
        if (!_active || !_hostReady || !IsHostSized() || _started || _starting)
        {
            return;
        }

        _startTimer.Stop();
        StartPlaybackAsync().FireAndForget();
    }

    private async Task StartPlaybackAsync(bool preserveAutoReload = false)
    {
        if (_starting)
        {
            return;
        }

        if (!preserveAutoReload)
        {
            _lastAutoReloadTicks = 0;
        }

        _starting = true;
        try
        {
            await StartPlaybackCoreAsync();
        }
        finally
        {
            _starting = false;
        }
    }

    private async Task AutoReloadAsync()
    {
        var generation = _playbackGeneration;
        if (!_vodMode || generation != _playbackGeneration ||
            Environment.TickCount64 - _lastAutoReloadTicks < AutoReloadMinIntervalMs)
        {
            return;
        }

        _lastAutoReloadTicks = Environment.TickCount64;
        ReportVodProgress(force: true);
        if (generation != _playbackGeneration)
        {
            return;
        }

        if (_userPaused || !_autoplay || _vodNext is null ||
            !await _vodNext(CancellationToken.None))
        {
            _stopped = true;
            UpdateTransportButton();
        }

        // The callback opened the next item through the shell; its PlayVodAsync reset the state.
    }

    /// <summary>
    /// The provider dropped a film mid-stream: reopen it from the current position (one silent
    /// reload per minute-of-playback budget, as in Core), then surface an error when spent.
    /// </summary>
    private async Task ReloadVodAfterDropAsync()
    {
        var generation = _playbackGeneration;
        if (!_vodMode || _userPaused || _starting)
        {
            return;
        }

        var positionMs = (long)Math.Max(0, _state.Position.TotalMilliseconds);
        var next = VodEndPolicy.NextReconnect(_vodMidStreamReloads, _vodMidStreamReloadAtMs, positionMs, budget: 1);
        if (next is null)
        {
            _stopped = true;
            UpdateTransportButton();
            ShowError(T.Get("Common.Error", T.Get("Error.StreamFailed", T.Get("Error.StreamNoData"))));
            return;
        }

        _vodMidStreamReloads = next.Value;
        _vodMidStreamReloadAtMs = positionMs;
        ReportVodProgress(force: true);
        if (generation != _playbackGeneration)
        {
            return;
        }

        _vodStartSeconds = positionMs / 1000;
        _needsFresh = true; // Stalker links are single-use: resolve a fresh one before reopening.
        await StartPlaybackAsync(preserveAutoReload: true);
    }

    private async Task ReconnectAsync()
    {
        var generation = _playbackGeneration;
        if (_reconnecting || _starting || !_active || !_started || _stopped ||
            _userPaused || _vodMode)
        {
            return;
        }

        var decision = _reconnectPolicy.NoteFailure();
        AppLogger.Log(
            $"Live stream ended; attempt {_reconnectPolicy.Attempts} delay={decision.Delay.TotalMilliseconds:0} stop={decision.Stop}");
        if (!decision.ShouldReconnect)
        {
            SetReconnecting(false);
            ShowError(T.Get("Common.Error", T.Get("Error.StreamFailed", T.Get("Error.StreamNoData"))));
            return;
        }

        _reconnecting = true;
        ShowReconnectNoticeAsync(generation).FireAndForget();
        if (decision.Delay > TimeSpan.Zero)
        {
            await Task.Delay(decision.Delay);
        }

        if (generation != _playbackGeneration || !_active || _stopped || _userPaused)
        {
            _reconnecting = false;
            SetReconnecting(false);
            return;
        }

        // Stalker links are single-use: resolve a fresh one before reopening mpv.
        _needsFresh = true;
        await StartPlaybackAsync(preserveAutoReload: true);
        _reconnecting = false;
        SetReconnecting(false);
    }

    private async Task ShowReconnectNoticeAsync(int generation)
    {
        while (_reconnecting && generation == _playbackGeneration)
        {
            if (_reconnectPolicy.NoticeDue())
            {
                SetReconnecting(true);
                return;
            }

            await Task.Delay(500);
        }
    }

    private void OnHostCreated(object? sender, EventArgs e)
    {
        _hostReady = true;
        _host.SetVisible(_active);
        _startTimer.Start();
        Dispatcher.BeginInvoke(() =>
        {
            _host.SetVisible(_active);
            TryStartPlayback();
        });
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_loadedWired)
        {
            _loadedWired = true;
            _hostWindow = Window.GetWindow(this);
            if (_hostWindow is not null)
            {
                _hostWindow.LocationChanged += OnHostMoved;
                _hostWindow.SizeChanged += OnHostMoved;
                _hostWindow.StateChanged += OnHostStateChanged;
                _hostWindow.Deactivated += OnHostDeactivated;
                _hostWindow.Activated += OnHostActivated;
            }
        }

        UpdateMetrics();
        PositionOverlay();
        if (!_active)
        {
            _host.SetVisible(false);
        }

        TryStartPlayback();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateMetrics();
        PositionOverlay();
        if (_active && PlayerOverlay.IsOpen)
        {
            Dispatcher.BeginInvoke(RefreshOverlayLayout);
        }

        TryStartPlayback();
        if (_active && _started)
        {
            UpdateFraming().FireAndForget();
        }
    }

    private void UpdateMetrics()
    {
        _metrics.Width = ActualWidth;
        _metrics.Height = ActualHeight;
    }

    /// <summary>Absolute placement is recalculated from the host screen origin on every move/resize.</summary>
    private void PositionOverlay()
    {
        if (!PlayerOverlay.IsOpen || !IsLoaded || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var origin = PointToScreen(new Point(0, 0));
        PlayerOverlay.HorizontalOffset = origin.X;
        PlayerOverlay.VerticalOffset = origin.Y;
        PlayerOverlay.UpdateLayout();
    }

    /// <summary>Popup caps itself at 75% of the screen; size its root to the full player area.</summary>
    private void RefreshOverlayLayout()
    {
        if (!_active || !PlayerOverlay.IsOpen)
        {
            return;
        }

        PlayerOverlay.UpdateLayout();
        PositionOverlay();
        var parent = VisualTreeHelper.GetParent(OverlayRoot);
        while (parent is not null)
        {
            if (parent is FrameworkElement root && root.GetType().Name == "PopupRoot")
            {
                root.Width = ActualWidth;
                root.Height = ActualHeight;
                root.UpdateLayout();
                break;
            }

            parent = VisualTreeHelper.GetParent(parent);
        }
    }

    /// <summary>Detach the overlay on focus loss so it never covers other system windows.</summary>
    private void OnHostDeactivated(object? sender, EventArgs e)
    {
        if (!_active)
        {
            return;
        }

        _windowDragActive = false;
        PlayerOverlay.IsOpen = false;
        _idleTimer.Stop();
    }

    private void OnHostActivated(object? sender, EventArgs e) => ShowOverlay();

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

    /// <summary>The popup HWND only exists after Opened, so align it once it is realized.</summary>
    private void OnOverlayOpened(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(PositionOverlay);
        Dispatcher.BeginInvoke(RefreshOverlayLayout);
    }

    /// <summary>mpv owns the video HWND, so WPF never sees mouse input over the stream.</summary>
    private IntPtr OnMouseActivity(int code, IntPtr wParam, IntPtr lParam)
    {
        // A release outside the active-host branch must still end a drag; otherwise the
        // following moves keep dragging the window and are swallowed from the shell.
        if (code >= 0 && _windowDragActive && wParam.ToInt32() == WmLButtonUp)
        {
            _windowDragActive = false;
            // Let the system see the release so it can end the pending mouse capture.
            return NativeMethods.CallNextHookEx(_mouseHook, code, wParam, lParam);
        }

        if (code >= 0 && _active && _hostWindow is { IsActive: true } host && !_fullscreen)
        {
            var message = wParam.ToInt32();
            var handle = new WindowInteropHelper(host).Handle;
            var data = System.Runtime.InteropServices.Marshal
                .PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);

            if (message == WmLButtonDown && IsPointerInHeader(data.Point.X, data.Point.Y) &&
                NativeMethods.GetWindowRect(handle, out var windowRect))
            {
                _windowDragOrigin = data.Point;
                _windowDragLast = data.Point;
                _windowDragRect = windowRect;
                _windowDragActive = true;
                return IntPtr.Zero;
            }

            if (_windowDragActive && message == WmMouseMove &&
                (data.Point.X != _windowDragLast.X || data.Point.Y != _windowDragLast.Y))
            {
                _windowDragLast = data.Point;
                NativeMethods.SetWindowPos(
                    handle,
                    IntPtr.Zero,
                    _windowDragRect.Left + data.Point.X - _windowDragOrigin.X,
                    _windowDragRect.Top + data.Point.Y - _windowDragOrigin.Y,
                    _windowDragRect.Right - _windowDragRect.Left,
                    _windowDragRect.Bottom - _windowDragRect.Top,
                    0x0014);
                return IntPtr.Zero;
            }
        }

        if (code >= 0 && _active && _gestures && !_windowDragActive && _hostWindow is { IsActive: true } &&
            IsPointerInPlayer() && wParam.ToInt32() == WmMouseWheel)
        {
            var data = System.Runtime.InteropServices.Marshal
                .PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
            var steps = unchecked((short)((data.MouseData >> 16) & 0xFFFF)) / 120;
            if (steps != 0)
            {
                var brightness = (NativeMethods.GetKeyState(0x10) & 0x8000) != 0;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (brightness)
                    {
                        AdjustBrightness(steps * 5);
                    }
                    else
                    {
                        AdjustVolume(steps * _volumeStep);
                    }
                }));
                return IntPtr.Zero;
            }
        }

        if (code >= 0 &&
            _active &&
            _hostWindow is { IsActive: true } &&
            IsPointerInPlayer() &&
            (wParam.ToInt32() is WmMouseMove or WmLButtonDown or WmRButtonDown or WmMouseWheel) &&
            Environment.TickCount64 - _lastOverlayWakeTicks >= 100)
        {
            // Mouse hooks can fire >100 times per second. Time-based throttling cannot get
            // stuck with the overlay asleep if a dispatcher callback is delayed.
            _lastOverlayWakeTicks = Environment.TickCount64;
            Dispatcher.BeginInvoke(new Action(ShowOverlay));
        }

        return NativeMethods.CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private bool IsPointerInHeader(int x, int y)
    {
        if (HeaderBar.ActualHeight <= 0)
        {
            return false;
        }

        var origin = PointToScreen(new Point(0, 0));
        var header = new System.Windows.Rect(origin.X, origin.Y, ActualWidth, HeaderBar.ActualHeight);
        if (!header.Contains(x, y))
        {
            return false;
        }

        var local = OverlayRoot.PointFromScreen(new Point(x, y));
        return OverlayRoot.InputHitTest(local) is not DependencyObject element ||
               FindAncestor<System.Windows.Controls.Button>(element) is null;
    }

    private bool IsPointerInPlayer()
    {
        if (!NativeMethods.GetCursorPos(out var point) || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return false;
        }

        var origin = PointToScreen(new Point(0, 0));
        return point.X >= origin.X && point.X <= origin.X + ActualWidth &&
               point.Y >= origin.Y && point.Y <= origin.Y + ActualHeight;
    }

    private void OnHostMoved(object? sender, EventArgs e) => PositionOverlay();

    private void OnHostStateChanged(object? sender, EventArgs e)
    {
        if (_hostWindow?.WindowState == WindowState.Minimized)
        {
            PlayerOverlay.IsOpen = false;
            _idleTimer.Stop();
        }
        else if (_active)
        {
            _host.SetVisible(true);
            ShowOverlay();
            Dispatcher.BeginInvoke(RefreshOverlayLayout);
        }
    }

    private void ApplyMetadata()
    {
        ChannelNameText.Text = _title;
        // Engine only until the new stream reports its size — never the previous stream's height.
        UpdateHeaderSubtitle(_state.Engine, 0);
        ChannelNumberText.Text = _channel is null
            ? string.Empty
            : _channel.Id.NativeId.Split('#')[0];
        ChannelLogo.SetRequest(ChannelLogoImage, new LogoRequest(_logoUrl, _title));
        NowTitleText.Text = T.Get("Player.NoProgramme");
        NextTitleText.Text = T.Get("Player.NoProgramme");
        NowTimeText.Text = string.Empty;
        NextTimeText.Text = string.Empty;
        NowProgress.Value = 0;

        _favorite = _channel is not null && (IsFavorite?.Invoke(_channel) ?? false);
        UpdateFavoriteButton();
        UpdateMuteButton();
        UpdateSubtitleButton();
        UpdateTransportButton();
        UpdateTimeline();
        UpdateFraming();

        SourcesCurrentText.Text = string.IsNullOrWhiteSpace(_title)
            ? string.Empty
            : T.Get("Player.SourcesCurrent", _title);
        UpdateStreamInfo(null);
        InfoRungText.Text = T.Get("Player.InfoRungDefault");
        ErrorPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Stable per-item track-memory key (Core pin-key shape): the caller's track key for
    /// VOD (series-level for episodes), <c>sourceId:LIVE|CATCHUP:nativeId</c> for channels,
    /// else the item key verbatim / the URL as last resort (Core <c>contentKey ?: url</c>).
    /// Runs at playback start, when the catch-up flag for this play is already set.
    /// </summary>
    private string? ResolveTrackPrefsKey()
    {
        if (_vodMode)
        {
            if (!string.IsNullOrWhiteSpace(_vodTrackKey))
            {
                return _vodTrackKey;
            }

            if (!string.IsNullOrWhiteSpace(_vodItemKey))
            {
                return VodKey.TryParse(_vodItemKey, out var key)
                    ? $"{key.SourceId}:MOVIE:{key.NativeId}"
                    : _vodItemKey;
            }

            return string.IsNullOrWhiteSpace(_playback.Url) ? null : _playback.Url;
        }

        if (_channel is { } channel)
        {
            var nativeId = channel.Id.NativeId.Split('#')[0];
            return string.IsNullOrWhiteSpace(nativeId)
                ? _playback.Url
                : $"{channel.Id.SourceId}:{(_isCatchupArchive ? "CATCHUP" : "LIVE")}:{nativeId}";
        }

        return string.IsNullOrWhiteSpace(_playback.Url) ? null : _playback.Url;
    }

    /// <summary>Persists a manual audio pick by language under the captured profile/key
    /// (Core: a pick without a language stores nothing).</summary>
    private async Task RememberAudioPickAsync(string trackId)
    {
        if (!_persistChoices || _trackPrefsKey is null)
        {
            return;
        }

        var lang = _audioTracks.FirstOrDefault(t => t.Id == trackId)?.Lang?.Trim();
        if (!string.IsNullOrWhiteSpace(lang))
        {
            await _services.PlaybackTrackPrefs.SetAudioLangAsync(
                _trackPrefsProfileId, _trackPrefsKey, lang, CancellationToken.None).ConfigureAwait(true);
        }
    }

    /// <summary>Persists a manual subtitle pick by language — or the off sentinel for the
    /// menu's Off entry — under the captured profile/key.</summary>
    private async Task RememberSubtitlePickAsync(string trackId)
    {
        if (!_persistChoices || _trackPrefsKey is null)
        {
            return;
        }

        if (trackId == "no")
        {
            await _services.PlaybackTrackPrefs.SetSubtitleLangAsync(
                _trackPrefsProfileId, _trackPrefsKey, TrackMemoryPolicy.SubtitlesOff, CancellationToken.None)
                .ConfigureAwait(true);
            return;
        }

        var lang = _subtitleTracks.FirstOrDefault(t => t.Id == trackId)?.Lang?.Trim();
        if (!string.IsNullOrWhiteSpace(lang))
        {
            await _services.PlaybackTrackPrefs.SetSubtitleLangAsync(
                _trackPrefsProfileId, _trackPrefsKey, lang, CancellationToken.None).ConfigureAwait(true);
        }
    }

    private async Task StartPlaybackCoreAsync()
    {
        _stopped = false;
        _reportedError = null;
        ErrorPanel.Visibility = Visibility.Collapsed;
        UpdateTransportButton();
        SetConnecting();
        SetReconnecting(false);

        try
        {
            if (_needsFresh && _refresh is not null)
            {
                _playback = await _refresh(CancellationToken.None);
            }

            if (!_forceInternalPlayer && ShouldUseExternalPlayer(_playback.Url))
            {
                LaunchExternalPlayer();
                return;
            }

            await _player.ApplySettingsAsync(_playerSettings, CancellationToken.None);
            await LoadSkipSegmentsAsync(CancellationToken.None);
            var start = _vodMode && _resume && _vodStartSeconds > 0 ? _vodStartSeconds : (long?)null;

            // Remembered track languages for this item, under the profile captured at
            // playback start (14.2 pattern): a mid-playback profile switch must neither
            // read the new profile's choices nor stamp manual picks into it.
            _trackPrefsProfileId = _services.CaptureProfileContext().ProfileId;
            _trackPrefsKey = ResolveTrackPrefsKey();
            string? preferredAudioLang = null;
            string? preferredSubtitleLang = null;
            if (_persistChoices && _trackPrefsKey is not null)
            {
                try
                {
                    var remembered = await _services.PlaybackTrackPrefs.GetTracksAsync(
                        _trackPrefsProfileId, _trackPrefsKey, CancellationToken.None);
                    preferredAudioLang = remembered.AudioLang;
                    preferredSubtitleLang = remembered.SubtitleLang;
                }
                catch (Exception ex)
                {
                    AppLogger.Log("Failed to load remembered track languages", ex);
                }
            }

            await _player.OpenAsync(
                new PlaybackRequest(
                    _playback.Url, _playback.UserAgent, _playback.Referer, start, _title,
                    IsLive: !_vodMode && _channel is not null,
                    HttpProxy: _services.MpvProxy,
                    Speed: _speed,
                    DrmScheme: _channel?.DrmScheme,
                    HttpHeaders: _playback.HttpHeaders,
                    // Catch-up stays IsLive for buffering/reconnect, but is a seekable archive
                    // (also at offset 0, the "watch from programme start" entry point).
                    IsArchive: _isCatchupArchive,
                    PreferredAudioLang: preferredAudioLang,
                    PreferredSubtitleLang: preferredSubtitleLang),
                CancellationToken.None);
            _needsFresh = false;
            _started = true;
            await _player.SetMutedAsync(_muted, CancellationToken.None);
            await _player.SetSubtitlesAsync(_subtitles, CancellationToken.None);
            await _player.SetVolumeAsync(_volume, CancellationToken.None);
            await ApplySubtitleTimingAsync(CancellationToken.None);
            UpdateFraming().FireAndForget();
        }
        catch (Exception ex)
        {
            _stopped = true;
            AppLogger.Log("Failed to start playback", ex);
            ShowError(ex is MpvPlayer.MpvUnavailableException
                ? T.Get("Error.MpvUnavailable")
                : T.Get("Common.Error", ex.Message));
            UpdateTransportButton();
        }
    }

    // ---------------------------------------------------------------- F3 playback helpers

    /// <summary>
    /// Optional read-only TheIntroDB lookup for VOD. A missing key, metadata or network answer is
    /// silent; playback continues with no skip segments. The key is only sent as a Bearer header.
    /// </summary>
    private async Task LoadSkipSegmentsAsync(CancellationToken ct)
    {
        _skipSegments = Array.Empty<SkipSegment>();
        UpdateSkipButton();
        await _player.SetSkipSegmentsAsync(_skipSegments, ct);
        if (!_vodMode || _vodItemKey is null || !_playerGeneral.GetBool("skip_intro"))
        {
            return;
        }

        try
        {
            var key = VodKey.Parse(_vodItemKey);
            var metadata = await _services.VodLibraryStore.GetMetadataAsync(key.Value, ct);
            if (!int.TryParse(metadata?.TmdbId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tmdbId) ||
                tmdbId <= 0)
            {
                return;
            }

            // Episodes are keyed by their own native id but TMDB numbers are stored on the row;
            // the series row has no duration, so read both before asking TheIntroDB.
            var episode = await _services.VodQuery.GetEpisodeAsync(key.NativeId, ct);
            var title = await _services.VodLibrary.GetAsync(key, ct);
            var durationMs = (episode?.DurationSecs ?? title?.DurationSecs ?? 0) * 1000L;
            var segments = await _services.IntroDb.SegmentsAsync(
                tmdbId,
                episode?.SeasonNumber,
                episode?.EpisodeNumber,
                durationMs,
                _playerGeneral.Get("introdb_key"),
                ct);
            _skipSegments = segments;
            await _player.SetSkipSegmentsAsync(segments, ct);
            UpdateSkipButton();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Verbose("TheIntroDB lookup skipped: " + ex.Message);
        }
    }

    private void UpdateSkipButton()
    {
        if (SkipIntroButton is null)
        {
            return;
        }

        var positionMs = (long)Math.Max(0, _state.Position.TotalMilliseconds);
        var segment = _skipSegments.FirstOrDefault(s => positionMs >= s.StartMs && positionMs < s.EndMs);
        SkipIntroButton.IsEnabled = segment is not null;
        SkipIntroButton.Tag = segment?.EndMs;
    }

    private async void OnSkipIntro(object sender, RoutedEventArgs e)
    {
        if (SkipIntroButton.Tag is not long endMs)
        {
            return;
        }

        try
        {
            await _player.SeekToAsync(endMs / 1000, CancellationToken.None);
            AppLogger.Verbose($"Skipped to {endMs} ms.");
            ShowOverlay();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to skip segment", ex);
        }
    }

    private async void OnSpeed(object sender, RoutedEventArgs e)
    {
        var direction = Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1;
        try
        {
            await ApplySpeedAsync(PlaybackSpeed.Step(_speed, direction));
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to change playback speed", ex);
        }
    }

    private async Task ApplySpeedAsync(double rate)
    {
        _speed = PlaybackSpeed.Clamp(rate);
        _playerSettings = _playerSettings with { Speed = _speed };
        SpeedText.Text = PlaybackSpeed.Format(_speed);
        await _player.SetSpeedAsync(_speed, CancellationToken.None);
        if (_persistChoices)
        {
            await _services.SaveGeneralSettingAsync(
                "playback_speed", _speed.ToString("0.##", CultureInfo.InvariantCulture));
        }

        ShowOverlay();
    }

    // ---------------------------------------------------------------- Persisted player preferences

    private void ReadPlayerSettings()
    {
        _playerGeneral = _services.GeneralSettings;
        _seekStep = Math.Clamp(_playerGeneral.GetInt("seek_step"), 1, 120);
        _volumeStep = Math.Clamp(_playerGeneral.GetInt("volume_step"), 1, 20);
        _gestures = _playerGeneral.GetBool("gestures");
        _pauseSeek = _playerGeneral.GetBool("pause_seek");
        _autoplay = _playerGeneral.GetBool("autoplay");
        _resume = _playerGeneral.GetBool("resume");
        _persistChoices = _playerGeneral.GetBool("persist_choices");
        _speed = PlaybackSpeed.Parse(_playerGeneral.Get("playback_speed"));
        _volume = Math.Clamp(_playerGeneral.GetInt("volume"), 0, _playerGeneral.GetBool("volume_boost") ? 200 : 130);
        _brightness = Math.Clamp(_playerGeneral.GetInt("brightness"), 0, 100);
        _subtitleTrack = ValueOr(_playerGeneral.Get("subtitle_track"), "auto");
        var audioTrack = ValueOr(_playerGeneral.Get("audio_track"), "auto");
        // Per-item track choices live in playback_prefs now (keyed by stable track key +
        // captured profile, stored as languages). The legacy player_choice_* general
        // values (bare engine ids) are no longer read or written.

        var aspect = ValueOr(_playerGeneral.Get("aspect"), "fit");
        _playerSettings = new PlayerSettings(
            aspect,
            Math.Clamp(_playerGeneral.GetInt("zoom"), 50, 200),
            _brightness,
            Math.Clamp(_playerGeneral.GetInt("fps"), 0, 120),
            _playerGeneral.GetBool("hdr"),
            audioTrack,
            _playerGeneral.GetBool("passthrough"),
            _playerGeneral.GetBool("volume_boost"),
            _subtitleTrack,
            Math.Clamp(_playerGeneral.GetInt("subtitle_size"), SubtitleStyle.ScaleMin, SubtitleStyle.ScaleMax),
            ValueOr(_playerGeneral.Get("subtitle_font"), "sans-serif"),
            _playerGeneral.Get("subtitle_color"),
            Math.Clamp(_playerGeneral.GetInt("subtitle_position"), 0, 150),
            SubtitleStyle.ClampOpacity(_playerGeneral.GetInt("subtitle_background")),
            _volume,
            ValueOr(_playerGeneral.Get("latency_profile"), "low"),
            ValueOr(_playerGeneral.Get("live_latency"), LiveBufferPolicy.Balanced),
            Math.Clamp(
                ValueOrInt(_playerGeneral.Get("live_custom_secs"), LiveBufferPolicy.DefaultCustomSecs),
                LiveBufferPolicy.CustomMinSecs,
                LiveBufferPolicy.CustomMaxSecs),
            Math.Clamp(
                ValueOrInt(_playerGeneral.Get("live_preroll_secs"), 0),
                0,
                LiveBufferPolicy.MaxPrerollSecs),
            _speed,
            SubtitleStyle.NormaliseAnchor(_playerGeneral.Get("subtitle_anchor")),
            SubtitleStyle.ClampOpacity(_playerGeneral.GetInt("subtitle_background")));
        SelectAspect(aspect);
        SpeedText.Text = PlaybackSpeed.Format(_speed);
    }

    private string SubtitleDelayKey
    {
        get
        {
            // Captured at playback start (with the track prefs, 16.3): a profile switch
            // mid-playback must not redirect delay reads/writes into the new profile.
            var profile = _trackPrefsProfileId;
            var content = _vodItemKey ?? (_channel is { } channel ? "live:" + channel.Id.NativeId : "player");
            return $"subtitle_delay_{profile}:{content}";
        }
    }

    private async Task ApplySubtitleTimingAsync(CancellationToken ct)
    {
        _subtitleDelayMs = Math.Clamp(_playerGeneral.GetInt(SubtitleDelayKey), -600_000, 600_000);
        await _player.SetSubtitleDelayAsync(_subtitleDelayMs, ct).ConfigureAwait(true);
        UpdateSubtitleDelayText();
    }

    private void UpdateSubtitleDelayText()
    {
        var seconds = _subtitleDelayMs / 1000d;
        SubtitleDelayText.Text = seconds.ToString("+0.#;-0.#;0", CultureInfo.InvariantCulture) + "s";
    }

    private static string ValueOr(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static int ValueOrInt(string value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private void OnGeneralSettingsChanged(object? sender, GeneralSettings settings)
    {
        // Wheel/key adjustments stay local to this playback; a settings save must not reset them.
        var volume = _volume;
        var brightness = _brightness;
        ReadPlayerSettings();
        _volume = Math.Clamp(volume, 0, _playerGeneral.GetBool("volume_boost") ? 200 : 130);
        _brightness = Math.Clamp(brightness, 0, 100);
        _playerSettings = _playerSettings with { Volume = _volume, BrightnessPercent = _brightness };
        if (_active)
        {
            _player.ApplySettingsAsync(_playerSettings, CancellationToken.None).FireAndForget();
        }
    }

    private bool ShouldUseExternalPlayer(string url)
    {
        var executable = _playerGeneral.Get("external_player_path");
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
        {
            return false;
        }

        var formats = _playerGeneral.Get("external_player_formats");
        if (string.IsNullOrWhiteSpace(formats))
        {
            return true;
        }

        var extension = System.IO.Path.GetExtension(url.Split('?', '#')[0]);
        return formats.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(format => string.Equals(System.IO.Path.GetExtension("x." + format.TrimStart('.')), extension,
                StringComparison.OrdinalIgnoreCase));
    }

    private void LaunchExternalPlayer()
    {
        try
        {
            var start = new ProcessStartInfo(_playerGeneral.Get("external_player_path"))
            {
                UseShellExecute = false,
            };
            start.ArgumentList.Add(_playback.Url);
            Process.Start(start);
            _started = false;
            _stopped = true;
            _host.SetVisible(false);
            UpdateTransportButton();
            ShowHint(T.Get("Player.ExternalLaunched"));
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to launch external player", ex);
            ShowError(T.Get("Common.Error", ex.Message));
        }
    }

    private void ShowHint(string text)
    {
        GestureText.Text = text;
        GestureFeedback.Visibility = Visibility.Visible;
        _hintTimer.Stop();
        _hintTimer.Start();
        ShowOverlay();
    }

    private async void AdjustVolume(int delta)
    {
        var maximum = _playerGeneral.GetBool("volume_boost") ? 200 : 130;
        var next = Math.Clamp(_volume + delta, 0, maximum);
        if (next == _volume)
        {
            return;
        }

        _volume = next;
        _playerSettings = _playerSettings with { Volume = _volume };
        try
        {
            if (_muted)
            {
                _muted = false;
                await _player.SetMutedAsync(false, CancellationToken.None);
                UpdateMuteButton();
            }
            await _player.SetVolumeAsync(_volume, CancellationToken.None);
            ShowHint(T.Get("Player.VolumeValue", _volume));
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to change volume", ex);
        }
    }

    private async void AdjustBrightness(int delta)
    {
        var next = Math.Clamp(_brightness + delta, 0, 100);
        if (next == _brightness)
        {
            return;
        }

        _brightness = next;
        _playerSettings = _playerSettings with { BrightnessPercent = _brightness };
        try
        {
            await _player.ApplySettingsAsync(_playerSettings, CancellationToken.None);
            ShowHint(T.Get("Player.BrightnessValue", _brightness));
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to change brightness", ex);
        }
    }

    private void SetConnecting() => PlayPauseButton.ToolTip = T.Get("Player.Connecting");

    private void SetReconnecting(bool active)
    {
        if (active)
        {
            ReconnectText.Text = T.Get("Player.Reconnecting");
        }

        _reconnectNoticeActive = active;
        RefreshLoadingChrome();
    }

    /// <summary>
    /// Buffering/stall chrome from the 16.1 engine state (Mobile draws the same pair over
    /// the picture: a spinner while buffering, the reconnecting line once a live stall is
    /// established). The spinner shows while the engine is filling its cache or the stall
    /// watchdog has fired — never over a deliberate user pause, never under the error
    /// panel. The reconnecting line shows during a reconnect attempt or a live stall.
    /// </summary>
    private void RefreshLoadingChrome()
    {
        var state = _state;
        var showBuffering = (state.IsBuffering || state.StalledSinceMs is not null)
            && state.Error is null && !_userPaused && !state.IsPaused;
        BufferingIndicator.Visibility = showBuffering ? Visibility.Visible : Visibility.Collapsed;

        var stalledNotice = !_vodMode && state.StalledSinceMs is not null;
        if (stalledNotice)
        {
            ReconnectText.Text = T.Get("Player.Reconnecting");
        }

        ReconnectNotice.Visibility = (_reconnectNoticeActive || stalledNotice) && state.Error is null
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async Task StopAsync()
    {
        try
        {
            await _player.StopAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to stop playback", ex);
        }

        _stopped = true;
        _needsFresh = true;
        _paused = false;
        _userPaused = false;
        _reconnecting = false;
        _reconnectPolicy.Reset();
        SetReconnecting(false);
    }

    private async Task UpdateCatchupAvailabilityAsync(CancellationToken ct)
    {
        var enabled = false;
        if (_channel is not null && !_vodMode)
        {
            var source = await _services.Sources.GetAsync(_channel.Id.SourceId, ct);
            enabled = source is not null && (_channel.Catchup || source.CatchupDays > 0 ||
                string.Equals(source.Kind, "xtream", StringComparison.OrdinalIgnoreCase));
        }
        await Dispatcher.InvokeAsync(() =>
        {
            CatchupButton.IsEnabled = enabled;
            RewindButton.IsEnabled = enabled;
            ForwardButton.IsEnabled = enabled;
        });
    }

    private async void OnCatchup(object sender, RoutedEventArgs e) => await PlayCatchupAsync(0);

    private async void OnTimeshiftBackward(object sender, RoutedEventArgs e) => await StepTimeshiftAsync(1);

    private async void OnTimeshiftForward(object sender, RoutedEventArgs e) => await StepTimeshiftAsync(-1);

    /// <summary>Moves back or forward through F2's catch-up jumps, ending at live.</summary>
    private async Task StepTimeshiftAsync(int direction)
    {
        if (_channel is null || _vodMode)
        {
            return;
        }

        var source = await _services.Sources.GetAsync(_channel.Id.SourceId, CancellationToken.None);
        if (source is null)
        {
            return;
        }

        var days = Math.Max(Math.Max(source.CatchupDays, _channel.CatchupDays), 7);
        var options = CatchupJumps.OptionsFor(days * 24 * 3600);
        var offset = direction > 0
            ? options.FirstOrDefault(o => o > _timeshiftOffsetSeconds, int.MaxValue)
            : options.LastOrDefault(o => o < _timeshiftOffsetSeconds, 0);
        if (direction < 0 && offset == 0)
        {
            await GoLiveAsync();
            return;
        }

        if (offset == int.MaxValue)
        {
            ShowError(T.Get("Player.CatchupUnavailable"));
            return;
        }

        await PlayCatchupAsync(offset);
    }

    private async Task PlayCatchupAsync(int offsetSeconds)
    {
        if (_channel is null)
        {
            return;
        }

        var source = await _services.Sources.GetAsync(_channel.Id.SourceId, CancellationToken.None);
        if (source is null)
        {
            return;
        }

        var key = _channel.Id.NativeId.Split('#')[0];
        var now = DateTimeOffset.UtcNow;
        var instant = CatchupJumps.InstantFor(offsetSeconds, now);
        var programmes = await _services.Programmes.ListAsync(
            new GuideWindow([key], now.AddDays(-7), now.AddHours(3)), CancellationToken.None);
        var current = programmes
            .Where(p => p.StartUtc <= instant && p.EndUtc > instant)
            .OrderByDescending(p => p.StartUtc)
            .FirstOrDefault()
            ?? programmes
                .Where(p => p.StartUtc <= now && p.EndUtc > now)
                .OrderByDescending(p => p.StartUtc)
                .FirstOrDefault();
        if (current is null)
        {
            ShowError(T.Get("Player.CatchupUnavailable"));
            return;
        }

        var url = _services.Catchup.Resolve(source, _channel, current, instant);
        if (string.IsNullOrWhiteSpace(url))
        {
            ShowError(T.Get("Player.CatchupUnavailable"));
            return;
        }

        _playback = new ResolvedPlayback(
            url,
            source.UserAgent,
            source.Referer,
            StreamHeaders.HeadersWithReferer(_channel.HttpHeaders, source.Referer));
        _timeshiftOffsetSeconds = offsetSeconds;
        _isCatchupArchive = true;
        _forceInternalPlayer = false;
        _needsFresh = false;
        await StartPlaybackCoreAsync();
        ShowOverlay();
    }

    private void ShowError(string message)
    {
        SetReconnecting(false);
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
        PanelLayer.IsHitTestVisible = true;
        ShowOverlay();
    }

    private async Task LoadEpgAsync(CancellationToken ct)
    {
        await UpdateCatchupAvailabilityAsync(ct);
        if (_channel is null)
        {
            return;
        }

        try
        {
            var key = _channel.Id.NativeId.Split('#')[0];
            var from = DateTimeOffset.UtcNow.AddMinutes(-10);
            var programmes = new List<Programme>();
            await foreach (var programme in _services.Programmes.StreamAsync(
                               new EpgGuideRequest([key], from, from.AddHours(3)), ct))
            {
                programmes.Add(programme);
            }

            ct.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow;
            var current = programmes.FirstOrDefault(p => p.StartUtc <= now && p.EndUtc > now);
            var next = programmes.Where(p => p.StartUtc > now).OrderBy(p => p.StartUtc).FirstOrDefault();
            var progress = current is null
                ? 0d
                : (now - current.StartUtc).TotalMinutes /
                  Math.Max(1d, (current.EndUtc - current.StartUtc).TotalMinutes);

            await Dispatcher.InvokeAsync(() =>
            {
                if (!_active)
                {
                    return;
                }

                NowTitleText.Text = current?.Title ?? T.Get("Player.NoProgramme");
                NowTimeText.Text = current is null
                    ? string.Empty
                    : $"{current.StartUtc.LocalDateTime:HH:mm} – {current.EndUtc.LocalDateTime:HH:mm}";
                NextTitleText.Text = next?.Title ?? T.Get("Player.NoProgramme");
                NextTimeText.Text = next is null
                    ? string.Empty
                    : $"{next.StartUtc.LocalDateTime:HH:mm} – {next.EndUtc.LocalDateTime:HH:mm}";
                NowProgress.Value = Math.Clamp(progress * 100, 0, 100);
            });
        }
        catch (OperationCanceledException)
        {
            // A newer channel replaced this request.
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to load player EPG preview", ex);
        }
    }

    /// <summary>Android TopRow detail line ("MPV · 360p"): the engine chip plus the video height
    /// mpv already reports through PlaybackState. The height suffix appears only once known.</summary>
    private void UpdateHeaderSubtitle(string? engine, int height)
    {
        var engineText = string.IsNullOrWhiteSpace(engine)
            ? "MPV"
            : engine.Trim().ToUpperInvariant();
        ChannelSubtitleText.Text = height > 0 ? $"{engineText} · {height}p" : engineText;
    }

    private void UpdateStreamInfo(StreamInfo? info)
    {
        const string pending = "Player.InfoPending";
        InfoEngineText.Text = string.IsNullOrWhiteSpace(info?.Engine) ? "mpv" : info.Engine;
        InfoFormatText.Text = Pending(info?.Format);
        InfoSourceText.Text = Pending(info?.Source);
        InfoVideoText.Text = Pending(info?.Video);
        InfoHdrText.Text = Describe(info?.Hdr ?? StreamHdrMode.Unknown);
        InfoInterlacingText.Text = Describe(info?.Interlacing ?? StreamInterlacing.Unknown);
        InfoBitrateText.Text = Pending(info?.Bitrate);
        InfoDecoderText.Text = Describe(info?.Decoder ?? StreamDecoderKind.Unknown, info?.DecoderName);
        InfoAudioText.Text = Pending(info?.Audio);
        InfoAudioOutText.Text = Describe(info?.AudioOutput ?? StreamAudioOutputKind.Unknown, info?.AudioOutputName);
        InfoBufferText.Text = Pending(info?.Buffer);
        InfoLiveBufferText.Text = Pending(info?.LiveBuffer);

        static string Pending(string? value) => string.IsNullOrWhiteSpace(value) ? T.Get(pending) : value;
    }

    private static string Describe(StreamHdrMode value) => value switch
    {
        StreamHdrMode.Hdr10Pq => T.Get("Player.InfoHdr10"),
        StreamHdrMode.Hlg => T.Get("Player.InfoHlg"),
        StreamHdrMode.Sdr => T.Get("Player.InfoSdr"),
        _ => T.Get("Player.InfoPending"),
    };

    private static string Describe(StreamInterlacing value) => value switch
    {
        StreamInterlacing.Progressive => T.Get("Player.InfoInterlaceProgressive"),
        StreamInterlacing.DeinterlacedByPlayer => T.Get("Player.InfoInterlacePlayer"),
        StreamInterlacing.DeinterlacedByDevice => T.Get("Player.InfoInterlaceDevice"),
        StreamInterlacing.NotDeinterlaced => T.Get("Player.InfoInterlaceNone"),
        _ => T.Get("Player.InfoPending"),
    };

    private static string Describe(StreamDecoderKind value, string? name) => value switch
    {
        StreamDecoderKind.Hardware => T.Get("Player.InfoDecoderHardware", name ?? string.Empty),
        StreamDecoderKind.Software => T.Get("Player.InfoDecoderSoftware"),
        StreamDecoderKind.Named => T.Get("Player.InfoDecoderNamed", name ?? string.Empty),
        _ => T.Get("Player.InfoPending"),
    };

    private static string Describe(StreamAudioOutputKind value, string? name) => value switch
    {
        StreamAudioOutputKind.Passthrough => T.Get("Player.InfoAudioPassthrough", name ?? string.Empty),
        StreamAudioOutputKind.DecodedInApp => T.Get("Player.InfoAudioDecoded", name ?? string.Empty),
        StreamAudioOutputKind.Pcm => T.Get("Player.InfoAudioPcm", name ?? string.Empty),
        _ => T.Get("Player.InfoPending"),
    };

    private void OnPlaybackState(PlaybackState state)
    {
        var generation = _playbackGeneration;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (generation != _playbackGeneration)
            {
                return;
            }

            var wasEndReached = _state.EndReached;
            _state = state;
            RefreshLoadingChrome();
            if (!_vodMode && state.IsPlaying && state.Error is null && !_userPaused)
            {
                _reconnectPolicy.NotePlaying();
            }

            if (state.Width > 0 && state.Height > 0)
            {
                _videoWidth = state.Width;
                _videoHeight = state.Height;
            }

            UpdateHeaderSubtitle(state.Engine, state.Height);
            UpdateStreamInfo(state.Info);

            if (Math.Abs(state.Speed - _speed) > 0.001)
            {
                _speed = PlaybackSpeed.Clamp(state.Speed);
                SpeedText.Text = PlaybackSpeed.Format(_speed);
            }

            UpdateSkipButton();
            InfoRungText.Text = string.IsNullOrWhiteSpace(state.StartRung)
                ? T.Get("Player.InfoRungDefault")
                : state.StartRung;

            LiveBadge.Visibility = state.Duration <= TimeSpan.Zero ? Visibility.Visible : Visibility.Collapsed;
            UpdateTimeline();
            if (_vodMode && state.Duration > TimeSpan.Zero)
            {
                ReportVodProgress(force: false);
            }

            if (state.Error is not null)
            {
                if (!string.Equals(state.Error, _reportedError, StringComparison.Ordinal))
                {
                    _reportedError = state.Error;
                    AppLogger.Log(state.Error);
                }

                ShowError(T.Get("Common.Error", LocalizePlaybackError(state.Error)));
            }

            if (_paused != state.IsPaused)
            {
                _paused = state.IsPaused;
                UpdateTransportButton();
            }

            if (state.EndReached && !wasEndReached && !_userPaused)
            {
                if (_vodMode)
                {
                    // A natural finish advances; a mid-stream drop reloads from the position
                    // instead of silently moving on (or freezing on the last frame).
                    if (VodEndPolicy.ReachedEnd(
                            (long)Math.Max(0, state.Duration.TotalMilliseconds),
                            (long)Math.Max(0, state.Position.TotalMilliseconds)))
                    {
                        AutoReloadAsync().FireAndForget();
                    }
                    else
                    {
                        ReloadVodAfterDropAsync().FireAndForget();
                    }
                }
                else
                {
                    ReconnectAsync().FireAndForget();
                }
            }

            // Stall watchdog (16.1): the engine saw no position progress past its threshold.
            // Recovery stays with the existing seams above (live reconnect / VOD reload own
            // their budgets); this only fires once per stall signature, and the seams' own
            // generation/pause guards win over it.
            if (state.StalledSinceMs is { } stallSince)
            {
                if (_handledStallSince != stallSince && !_userPaused)
                {
                    _handledStallSince = stallSince;
                    AppLogger.Log($"Playback stall detected (since={stallSince}); invoking recovery.");
                    if (_vodMode)
                    {
                        ReloadVodAfterDropAsync().FireAndForget();
                    }
                    else
                    {
                        ReconnectAsync().FireAndForget();
                    }
                }
            }
            else
            {
                _handledStallSince = null;
            }
        }));
    }

    private static string LocalizePlaybackError(string? error) => error switch
    {
        null => string.Empty,
        MpvPlaybackError.NoVideo => T.Get("Error.StreamNoVideo"),
        MpvPlaybackError.Open => T.Get("Error.StreamOpen"),
        MpvPlaybackError.Read => T.Get("Error.StreamRead"),
        MpvPlaybackError.Format => T.Get("Error.StreamFormat"),
        MpvPlaybackError.Load => T.Get("Error.StreamLoad"),
        MpvPlaybackError.NoData => T.Get("Error.StreamNoData"),
        MpvPlaybackError.Unsupported => T.Get("Error.StreamUnsupported"),
        MpvPlaybackError.Network => T.Get("Error.StreamNetwork"),
        DrmPolicy.UnsupportedErrorCode => T.Get("Error.DrmUnsupported"),
        MpvPlayer.MpvUnavailableException.Code => T.Get("Error.MpvUnavailable"),
        _ when error.StartsWith(MpvPlaybackError.MpvPrefix, StringComparison.Ordinal) =>
            T.Get("Error.StreamMpv", error[MpvPlaybackError.MpvPrefix.Length..]),
        _ => error
    };

    private void ReportVodProgress(bool force)
    {
        if (!_vodMode || _vodItemKey is null || _vodProgress is null || (_timelineDragging && !force))
        {
            return;
        }

        var positionMs = (long)Math.Max(0, _state.Position.TotalMilliseconds);
        var durationMs = (long)Math.Max(0, _state.Duration.TotalMilliseconds);
        var now = Environment.TickCount64;
        if (!force && durationMs > 0 && now - _lastVodReportTicks < 2000)
        {
            return;
        }

        _lastVodReportTicks = now;
        _vodProgress(new VodPlaybackSnapshot(positionMs, durationMs, _state.EndReached));
    }

    private void ReportVodProgressAt(long positionMs, long durationMs)
    {
        if (!_vodMode || _vodItemKey is null || _vodProgress is null)
        {
            return;
        }

        _lastVodReportTicks = Environment.TickCount64;
        _vodProgress(new VodPlaybackSnapshot(positionMs, durationMs, EndReached: false));
    }

    private void UpdateTimeline()
    {
        // Live band parity (Mobile PlayerControls.kt:246-258 + PlayerLive.kt:418-446):
        // without an archive timeline there is no seek bar in Live — the LIVE badge
        // carries the state — and GO LIVE is absent (not disabled) at the live edge,
        // appearing only while rewound into the catch-up offset. The CURRENT TIME
        // plate replaces the bare clock text in Live (PlayerLive.kt:138-168).
        var live = !_vodMode;
        TimelineSlider.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        ElapsedText.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        DurationText.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        GoLiveButton.Visibility = live && _timeshiftOffsetSeconds > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        PlayerClockCard.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        TimelineSlider.IsHitTestVisible = _vodMode && _started && _state.Duration > TimeSpan.Zero;
        if (_state.Duration > TimeSpan.Zero)
        {
            if (!_timelineDragging)
            {
                var ratio = _state.Position.TotalSeconds / Math.Max(0.1, _state.Duration.TotalSeconds);
                TimelineSlider.Value = Math.Clamp(ratio * 100, 0, 100);
            }

            var elapsed = _timelineDragging
                ? TimeSpan.FromSeconds(_scrubTargetSeconds)
                : _state.Position;
            ElapsedText.Text = FormatTime(elapsed);
            // Android SeekBar caps: elapsed on the left, remaining ("-1:55:52") on the right.
            // Live keeps the total duration (or "LIVE" below) — there is no remaining there.
            var remaining = _state.Duration - elapsed;
            DurationText.Text = _vodMode
                ? "-" + FormatTime(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero)
                : FormatTime(_state.Duration);
        }
        else
        {
            TimelineSlider.Value = 100;
            ElapsedText.Text = T.Get("Player.Live");
            DurationText.Text = T.Get("Player.Live");
        }
    }

    /// <summary>Android formatTimestamp: "0:42" / "23:45" / "1:23:45" — the leading unit is
    /// never zero-padded.</summary>
    private static string FormatTime(TimeSpan value)
    {
        var totalSeconds = Math.Max(0, (long)value.TotalSeconds);
        var hours = totalSeconds / 3600;
        var minutes = totalSeconds % 3600 / 60;
        var seconds = totalSeconds % 60;
        return hours > 0
            ? $"{hours}:{minutes:00}:{seconds:00}"
            : $"{minutes}:{seconds:00}";
    }

    private void UpdateTransportButton()
    {
        PlayPauseButton.Content = _stopped || _paused ? OwnTVIcons.Play : OwnTVIcons.Pause;
        var label = _stopped
            ? T.Get("Player.Play")
            : _paused
                ? T.Get("Player.Resume")
                : T.Get("Player.Pause");
        PlayPauseButton.ToolTip = label;
        AutomationProperties.SetName(PlayPauseButton, label);
    }

    private void UpdateMuteButton()
    {
        MuteButton.Content = _muted ? OwnTVIcons.VolumeMute : OwnTVIcons.VolumeHigh;
        var label = T.Get(_muted ? "Player.Unmute" : "Player.Mute");
        MuteButton.ToolTip = label;
        AutomationProperties.SetName(MuteButton, label);
    }

    private void UpdateSubtitleButton()
    {
        SubtitleButton.Opacity = _subtitles ? 1 : 0.45;
        SubtitleButton.ToolTip = T.Get("Player.Subtitles");
    }

    private void UpdateFavoriteButton()
    {
        FavoriteButton.Style = (Style)FindResource(_favorite ? "PlayerFilledIconButton" : "PlayerIconButton");
        FavoriteButton.Content = _favorite ? OwnTVIcons.FavoriteFilled : OwnTVIcons.FavoriteOutline;
        FavoriteButton.ToolTip = T.Get("Player.Favorite");
    }

    private void OnOverlayActivity(object sender, MouseEventArgs e) => ShowOverlay();

    private void ShowOverlay()
    {
        if (!_active)
        {
            return;
        }

        PlayerClockText.Text = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
        PlayerClockDateText.Text = DateTime.Now.ToString("ddd, MMM d", CultureInfo.CurrentCulture);

        OverlayRoot.Visibility = Visibility.Visible;
        OverlayContent.Visibility = Visibility.Visible;
        if (!PlayerOverlay.IsOpen)
        {
            PlayerOverlay.IsOpen = true;
            PositionOverlay();
            Dispatcher.BeginInvoke(PositionOverlay);
            Dispatcher.BeginInvoke(RefreshOverlayLayout);
        }

        _idleTimer.Stop();
        _idleTimer.Start();
    }

    private void HideOverlayIfIdle()
    {
        if (ErrorPanel.Visibility == Visibility.Visible ||
            BufferingIndicator.Visibility == Visibility.Visible ||
            PanelLayer.Children.OfType<UIElement>().Any(panel => panel.Visibility == Visibility.Visible))
        {
            ShowOverlay();
            return;
        }

        PlayerOverlay.IsOpen = false;
        _idleTimer.Stop();
    }

    private void OnClosePanels(object sender, RoutedEventArgs e)
    {
        ClosePanels();
        ShowOverlay();
    }

    private void ClosePanels()
    {
        foreach (var panel in PanelLayer.Children.OfType<UIElement>())
        {
            panel.Visibility = Visibility.Collapsed;
        }
    }

    private bool AnyPanelOpen => PanelLayer.Children.OfType<UIElement>()
        .Any(panel => panel.Visibility == Visibility.Visible);

    private void OnToggleFullscreen(object sender, RoutedEventArgs e)
    {
        if (_hostWindow is null)
        {
            return;
        }

        if (_fullscreen)
        {
            RestoreWindowMode();
        }
        else
        {
            var handle = new WindowInteropHelper(_hostWindow).Handle;
            _previousWindowStyle = NativeMethods.GetWindowLong(handle, GwlStyle);
            _previousWindowState = _hostWindow.WindowState;
            NativeMethods.SetWindowLong(handle, GwlStyle, _previousWindowStyle & ~(WsCaption | WsThickFrame));
            _hostWindow.WindowState = WindowState.Normal;
            _hostWindow.WindowState = WindowState.Maximized;
            NativeMethods.SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, FrameChangedFlags);
            _fullscreen = true;
        }

        UpdateFullscreenButton();
        ShowOverlay();
        Dispatcher.BeginInvoke(RefreshOverlayLayout);
    }

    /// <summary>Restores the native frame without recreating the WPF HWND (which hosts mpv).</summary>
    private void RestoreWindowMode()
    {
        if (!_fullscreen || _hostWindow is null)
        {
            return;
        }

        var handle = new WindowInteropHelper(_hostWindow).Handle;
        _hostWindow.WindowState = _previousWindowState;
        NativeMethods.SetWindowLong(handle, GwlStyle, _previousWindowStyle);
        NativeMethods.SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, FrameChangedFlags);
        _fullscreen = false;
        UpdateFullscreenButton();
        Dispatcher.BeginInvoke(RefreshOverlayLayout);
    }

    private void UpdateFullscreenButton()
    {
        var label = T.Get(_fullscreen ? "Player.WindowMode" : "Player.Fullscreen");
        FullscreenButton.Content = _fullscreen ? OwnTVIcons.WindowRestore : OwnTVIcons.Fullscreen;
        FullscreenButton.ToolTip = label;
        AutomationProperties.SetName(FullscreenButton, label);
    }

    private void OpenPanel(Border panel)
    {
        ClosePanels();
        panel.Visibility = Visibility.Visible;
        ShowOverlay();
    }

    private void OnBack(object sender, RoutedEventArgs e) => Back();

    /// <summary>
    /// Mouse Back press captured over the video surface, where PreviewMouseDown never
    /// reaches the overlay (non-WPF airspace and transparent Popup pixels). With the
    /// overlay open this is exactly a press on the overlay (panel first, then back);
    /// with it hidden it executes the header back button, like Escape.
    /// </summary>
    public bool TryHandleMouseBackPress()
    {
        if (!_active)
        {
            return false;
        }

        // Mirror Escape (HandleKeyDown): with no panel open, mouse-back first leaves
        // fullscreen and keeps playing instead of executing the header back button.
        if (!AnyPanelOpen && _fullscreen)
        {
            RestoreWindowMode();
            ShowOverlay();
            return true;
        }

        if (PlayerOverlay.IsOpen && BackNavigation.TryHandleBack(OverlayRoot))
        {
            return true;
        }

        BackNavigation.ExecuteButton(BackButton);
        return true;
    }

    private void Back()
    {
        ReportVodProgress(force: true);
        RestoreWindowMode();
        _epgLoad?.Cancel();
        _ = StopAsync();
        _active = false;
        _host.SetVisible(false);
        ClosePanels();
        PlayerOverlay.IsOpen = false;
        Visibility = Visibility.Collapsed;
        _idleTimer.Stop();
        _startTimer.Stop();
        BackRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Close() => Back();

    /// <summary>Stops audio and detaches the popup while the shell is hidden by the tray.</summary>
    public void Suspend()
    {
        if (!_active)
        {
            return;
        }

        _ = StopAsync();
        _host.SetVisible(false);
        PlayerOverlay.IsOpen = false;
        _idleTimer.Stop();
        _startTimer.Stop();
    }

    public void Resume()
    {
        if (!_active)
        {
            return;
        }

        _host.SetVisible(true);
        ShowOverlay();
        Dispatcher.BeginInvoke(PositionOverlay);
        if (_stopped)
        {
            _userPaused = false;
            StartPlaybackAsync().FireAndForget();
        }
    }

    private async void OnRetry(object sender, RoutedEventArgs e)
    {
        _needsFresh = true;
        _userPaused = false;
        _reconnecting = false;
        _reconnectPolicy.Reset();
        await StartPlaybackAsync();
        ShowOverlay();
    }

    private async void OnPlayPause(object sender, RoutedEventArgs e)
    {
        if (_stopped || !_started)
        {
            await StartPlaybackAsync();
            return;
        }

        try
        {
            var pause = !_paused;
            // Resuming a live channel after a long pause goes back to the live edge instead of
            // playing the stale buffer (a catch-up archive continues where it was paused — it is
            // not live content, at any offset including 0).
            if (!pause && LiveResumePolicy.BackToLiveEdge(
                    live: !_vodMode && _channel is not null,
                    fromSavedCopy: _isCatchupArchive,
                    _pausedAtTicks,
                    Environment.TickCount64))
            {
                _needsFresh = true;
                _userPaused = false;
                _paused = false;
                _pausedAtTicks = 0;
                await StartPlaybackAsync(preserveAutoReload: true);
                ShowOverlay();
                return;
            }

            await _player.SetPausedAsync(pause, CancellationToken.None);
            _paused = pause;
            _userPaused = pause;
            _pausedAtTicks = pause ? Environment.TickCount64 : 0;
            UpdateTransportButton();
            ShowOverlay();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to toggle playback", ex);
            ShowError(T.Get("Common.Error", ex.Message));
        }
    }

    private void OnPrevious(object sender, RoutedEventArgs e) => Step(-1);

    private async void OnNext(object sender, RoutedEventArgs e)
    {
        // In VOD the transport Next is the next episode (the callback opens it through the shell);
        // in live it is the neighbouring channel.
        if (_vodMode && _vodNext is not null && !_userPaused)
        {
            ReportVodProgress(force: true);
            if (!await _vodNext(CancellationToken.None))
            {
                _stopped = true;
                UpdateTransportButton();
            }

            ShowOverlay();
            return;
        }

        Step(1);
    }

    private async void OnRewind(object sender, RoutedEventArgs e) => await Seek(-_seekStep);

    private async void OnForward(object sender, RoutedEventArgs e) => await Seek(_seekStep);

    private void OnTimelineSeekStart(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_started || !_vodMode || _state.Duration <= TimeSpan.Zero)
        {
            return;
        }

        e.Handled = true;
        _timelineDragging = true;
        _lastScrubSeekTicks = 0;
        _resumeAfterScrub = _pauseSeek && !_paused && !_userPaused;
        if (_resumeAfterScrub)
        {
            _player.SetPausedAsync(true, CancellationToken.None).FireAndForget();
        }

        TimelineSlider.CaptureMouse();
        UpdateScrubTarget(e.GetPosition(TimelineSlider));
        ShowOverlay();
    }

    private void OnTimelineDrag(object sender, MouseEventArgs e)
    {
        if (!_timelineDragging)
        {
            return;
        }

        e.Handled = true;
        UpdateScrubTarget(e.GetPosition(TimelineSlider));
    }

    private void OnTimelineSeekEnd(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_timelineDragging)
        {
            return;
        }

        e.Handled = true;
        EndTimelineSeek();
    }

    private void OnTimelineLostCapture(object sender, MouseEventArgs e) => EndTimelineSeek();

    private void OnTimelineValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_timelineDragging)
        {
            var target = TimeSpan.FromSeconds(_scrubTargetSeconds);
            ElapsedText.Text = FormatTime(target);
            if (_vodMode && _state.Duration > TimeSpan.Zero)
            {
                var remaining = _state.Duration - target;
                DurationText.Text = "-" + FormatTime(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            }
        }
    }

    private void UpdateScrubTarget(Point pointer)
    {
        var width = TimelineSlider.ActualWidth;
        if (width <= 0 || _state.Duration <= TimeSpan.Zero)
        {
            return;
        }

        var ratio = Math.Clamp(pointer.X / width, 0, 1);
        _scrubTargetSeconds = (long)Math.Round(ratio * _state.Duration.TotalSeconds);
        TimelineSlider.Value = ratio * 100;
        RequestScrubSeek(force: false);
    }

    private void RequestScrubSeek(bool force)
    {
        var now = Environment.TickCount64;
        if (!force && now - _lastScrubSeekTicks < 100)
        {
            return;
        }

        _lastScrubSeekTicks = now;
        _player.SeekToAsync(_scrubTargetSeconds, CancellationToken.None).FireAndForget();
    }

    private void EndTimelineSeek()
    {
        if (!_timelineDragging)
        {
            return;
        }

        _timelineDragging = false;
        if (TimelineSlider.IsMouseCaptured)
        {
            TimelineSlider.ReleaseMouseCapture();
        }

        RequestScrubSeek(force: true);
        ReportVodProgressAt(
            (long)Math.Round(_scrubTargetSeconds * 1000d),
            (long)Math.Max(0, _state.Duration.TotalMilliseconds));
        if (_resumeAfterScrub && !_userPaused)
        {
            _player.SetPausedAsync(false, CancellationToken.None).FireAndForget();
        }

        _resumeAfterScrub = false;
        ShowOverlay();
    }

    private async Task Seek(long seconds)
    {
        try
        {
            await _player.SeekAsync(seconds, CancellationToken.None);
            ShowOverlay();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to seek", ex);
        }
    }

    private async void OnGoLive(object sender, RoutedEventArgs e) => await GoLiveAsync();

    private async Task GoLiveAsync()
    {
        _needsFresh = true;
        _userPaused = false;
        _timeshiftOffsetSeconds = 0;
        _isCatchupArchive = false;
        await StartPlaybackAsync();
        ShowOverlay();
    }

    private void Step(int direction)
    {
        var neighbour = ChannelNeighbour?.Invoke(direction);
        if (neighbour is not null)
        {
            ChannelRequested?.Invoke(neighbour);
            return;
        }

        ShowOverlay();
    }

    private async void OnMute(object sender, RoutedEventArgs e)
    {
        _muted = !_muted;
        try
        {
            await _player.SetMutedAsync(_muted, CancellationToken.None);
            UpdateMuteButton();
            ShowOverlay();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to toggle mute", ex);
        }
    }

    private async void OnSubtitles(object sender, RoutedEventArgs e)
    {
        _subtitles = !_subtitles;
        try
        {
            await _player.SetSubtitlesAsync(_subtitles, CancellationToken.None);
            UpdateSubtitleButton();
            ShowOverlay();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to toggle subtitles", ex);
        }
    }

    private async void OnSubtitleOptions(object sender, RoutedEventArgs e)
    {
        OpenPanel(SubtitlePanel);
        UpdateSubtitleDelayText();
        await LoadSubtitleTracksAsync().ConfigureAwait(true);
    }

    private async Task LoadSubtitleTracksAsync()
    {
        _loadingSubtitleTracks = true;
        SubtitleList.Items.Clear();
        SubtitleList.Items.Add(new ListBoxItem
        {
            Tag = "no",
            Content = T.Get("Player.SubtitleOff"),
        });
        try
        {
            var tracks = await _player.GetSubtitleTracksAsync(CancellationToken.None).ConfigureAwait(true);
            _subtitleTracks = tracks;
            foreach (var track in tracks)
            {
                SubtitleList.Items.Add(new ListBoxItem { Tag = track.Id, Content = track.Label });
            }

            // Preselect what the engine actually has selected (the remembered/global
            // choice applied at load); fall back to the last picked id when the engine
            // reports no selected track (e.g. subtitles off).
            var selectedItem = SubtitleList.Items.OfType<ListBoxItem>()
                .FirstOrDefault(item => tracks.Any(t => t.Selected
                    && string.Equals(item.Tag as string, t.Id, StringComparison.Ordinal)));
            selectedItem ??= SubtitleList.Items.OfType<ListBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, _subtitleTrack, StringComparison.Ordinal));
            if (selectedItem is not null)
            {
                SubtitleList.SelectedItem = selectedItem;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to load subtitle tracks", ex);
        }
        finally
        {
            _loadingSubtitleTracks = false;
        }
    }

    private async void OnSubtitleSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSubtitleTracks || SubtitleList.SelectedItem is not ListBoxItem { Tag: string id })
        {
            return;
        }

        _subtitleTrack = id;
        try
        {
            await _player.SetSubtitleTrackAsync(id, CancellationToken.None).ConfigureAwait(true);
            await RememberSubtitlePickAsync(id).ConfigureAwait(true);

            ShowOverlay();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to select subtitle track", ex);
        }
    }

    private async void OnSubtitleDelayStep(object sender, RoutedEventArgs e)
    {
        var delta = ((sender as System.Windows.Controls.Button)?.Tag as string) switch
        {
            "back" => -500,
            "forward" => 500,
            _ => 0,
        };
        if (delta == 0)
        {
            return;
        }

        _subtitleDelayMs = Math.Clamp(_subtitleDelayMs + delta, -600_000, 600_000);
        try
        {
            await _player.SetSubtitleDelayAsync(_subtitleDelayMs, CancellationToken.None).ConfigureAwait(true);
            _playerGeneral = _services.GeneralSettings;
            await _services.SaveGeneralSettingAsync(
                SubtitleDelayKey,
                _subtitleDelayMs.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(true);
            _playerGeneral = _services.GeneralSettings;
            UpdateSubtitleDelayText();
            ShowOverlay();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to adjust subtitle timing", ex);
        }
    }

    private async void OnSubtitleDelayReset(object sender, RoutedEventArgs e)
    {
        _subtitleDelayMs = 0;
        try
        {
            await _player.SetSubtitleDelayAsync(0, CancellationToken.None).ConfigureAwait(true);
            await _services.SaveGeneralSettingAsync(SubtitleDelayKey, "0").ConfigureAwait(true);
            _playerGeneral = _services.GeneralSettings;
            UpdateSubtitleDelayText();
            ShowOverlay();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to reset subtitle timing", ex);
        }
    }

    private void OnFavorite(object sender, RoutedEventArgs e)
    {
        if (_channel is null)
        {
            return;
        }

        _favorite = !_favorite;
        FavoriteChanged?.Invoke(_channel, _favorite);
        UpdateFavoriteButton();
        ShowOverlay();
    }

    private void OnSources(object sender, RoutedEventArgs e) => OpenPanel(SourcesPanel);

    private void OnStreamInfo(object sender, RoutedEventArgs e) => OpenPanel(StreamInfoPanel);

    private void OnAspect(object sender, RoutedEventArgs e) => OpenPanel(AspectPanel);

    private async void OnAudioTracks(object sender, RoutedEventArgs e)
    {
        OpenPanel(AudioPanel);
        _loadingAudioTracks = true;
        AudioList.Items.Clear();
        try
        {
            var tracks = await _player.GetAudioTracksAsync(CancellationToken.None);
            _audioTracks = tracks;
            foreach (var track in tracks)
            {
                AudioList.Items.Add(new ListBoxItem { Tag = track.Id, Content = track.Label });
            }

            if (AudioList.Items.Count == 0)
            {
                AudioList.Items.Add(new ListBoxItem
                {
                    IsEnabled = false,
                    Content = T.Get("Player.NoAudioTracks")
                });
            }
            else
            {
                // Preselect the track the engine actually has selected (the remembered
                // choice from 16.3, applied at load), like the subtitle list.
                var selected = tracks.FirstOrDefault(t => t.Selected);
                if (selected is not null)
                {
                    AudioList.SelectedItem = AudioList.Items.OfType<ListBoxItem>()
                        .FirstOrDefault(item => string.Equals(item.Tag as string, selected.Id, StringComparison.Ordinal));
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to load audio tracks", ex);
        }
        finally
        {
            _loadingAudioTracks = false;
        }
    }

    private async void OnAudioSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingAudioTracks || AudioList.SelectedItem is not ListBoxItem { Tag: string id })
        {
            return;
        }

        try
        {
            await _player.SetAudioTrackAsync(id, CancellationToken.None);
            await RememberAudioPickAsync(id).ConfigureAwait(true);
            ShowOverlay();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to select audio track", ex);
        }
    }

    private void SelectAspect(string mode)
    {
        _aspect = mode;
        foreach (var item in AspectList.Items.OfType<ListBoxItem>())
        {
            if (string.Equals(item.Tag as string, mode, StringComparison.Ordinal))
            {
                AspectList.SelectedItem = item;
            }
        }
    }

    private void OnAspectSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AspectList.SelectedItem is not ListBoxItem { Tag: string mode } ||
            string.Equals(mode, _aspect, StringComparison.Ordinal))
        {
            return;
        }

        SelectAspect(mode);
        UpdateFraming().FireAndForget();
        ShowOverlay();
    }

    private Task UpdateFraming()
    {
        var width = Math.Max(1, VideoHost.ActualWidth);
        var height = Math.Max(1, VideoHost.ActualHeight);
        var zoom = Math.Log2(Math.Max(
            width / Math.Max(1, _videoWidth > 0 ? _videoWidth : width),
            height / Math.Max(1, _videoHeight > 0 ? _videoHeight : height)));
        return _player.SetAspectAsync(_aspect, zoom, CancellationToken.None);
    }

    public void HandleKeyDown(KeyEventArgs e)
    {
        if (!_active)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (AnyPanelOpen)
            {
                ClosePanels();
                ShowOverlay();
            }
            else if (_fullscreen)
            {
                // Esc first leaves fullscreen and keeps playing; a second Esc closes the player.
                RestoreWindowMode();
                ShowOverlay();
            }
            else
            {
                Back();
            }

            return;
        }

        ShowOverlay();
        if (e.Key is Key.Space or Key.P)
        {
            e.Handled = true;
            OnPlayPause(this, new RoutedEventArgs());
        }
        else if ((e.Key is Key.Left or Key.Right) && !AnyPanelOpen)
        {
            e.Handled = true;
            var direction = e.Key == Key.Left ? -1 : 1;
            if (_vodMode)
            {
                Seek(direction * _seekStep).FireAndForget();
            }
            else
            {
                Step(direction);
            }
        }
        else if ((e.Key is Key.Up or Key.Down) && !AnyPanelOpen)
        {
            e.Handled = true;
            AdjustVolume(e.Key == Key.Up ? _volumeStep : -_volumeStep);
        }
        else if (e.Key == Key.M)
        {
            e.Handled = true;
            OnMute(this, new RoutedEventArgs());
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        if (!_active)
        {
            return;
        }

        ApplyMetadata();
        SelectAspect(_aspect);
        UpdateFullscreenButton();
        ShowOverlay();
    });

    public void Dispose()
    {
        _epgLoad?.Cancel();
        _epgLoad?.Dispose();
        _epgLoad = null;
        _idleTimer.Stop();
        _startTimer.Stop();
        _hintTimer.Stop();
        _services.GeneralSettingsChanged -= OnGeneralSettingsChanged;
        if (_hostWindow is not null)
        {
            _hostWindow.LocationChanged -= OnHostMoved;
            _hostWindow.SizeChanged -= OnHostMoved;
            _hostWindow.StateChanged -= OnHostStateChanged;
            _hostWindow.Deactivated -= OnHostDeactivated;
            _hostWindow.Activated -= OnHostActivated;
        }

        T.LanguageChanged -= OnLanguageChanged;
        _host.HostCreated -= OnHostCreated;
        PlayerOverlay.Opened -= OnOverlayOpened;
        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }

        _mouseProc = null;
        _subscription.Dispose();
        _player.Dispose();
    }
}

internal static class FireAndForgetExtensions
{
    public static void FireAndForget(this Task task) => _ = Observe(task);

    private static async Task Observe(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            AppLogger.Log("Background player task failed", ex);
        }
    }
}
