using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using Point = System.Windows.Point;
using OwnTV.Application;
using OwnTV.Application.Ports;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Interop;
using OwnTV.Desktop.App.Localization;
using OwnTV.Player.Mpv;

namespace OwnTV.Desktop.App.Views;

public partial class PlayerWindow : Window
{
    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const long DoubleClickMs = 500;

    private static readonly TimeSpan OverlayIdleDelay = TimeSpan.FromSeconds(3);

    private readonly MpvPlayer _player = new();
    private readonly Func<CancellationToken, Task<ResolvedPlayback>>? _refreshPlayback;
    private ResolvedPlayback _playback;
    private readonly IDisposable _subscription;
    private readonly DispatcherTimer _overlayIdleTimer = new();
    private readonly DispatcherTimer _mousePollTimer = new();
    private readonly DispatcherTimer _clockTimer = new();
    private readonly OverlayPreferences _overlayPreferences;
    private nint _mouseHook;
    private NativeMethods.LowLevelMouseProc? _mouseHookProc;
    private Point _lastCursor;
    private long _lastHookClickTick;
    private bool _opened;
    private bool _paused;
    private bool _stopped;
    private bool _needsFreshPlayback;
    private bool _fullscreen;
    private WindowState _restoreState;
    private WindowStyle _restoreStyle;
    private double _restoreLeft;
    private double _restoreTop;
    private double _restoreWidth;
    private double _restoreHeight;
    private string? _reportedError;
    private Func<string> _status = null!;

    private static TranslationSource T => TranslationSource.Instance;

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
        _ when error.StartsWith(MpvPlaybackError.MpvPrefix, StringComparison.Ordinal) =>
            T.Get("Error.StreamMpv", error[MpvPlaybackError.MpvPrefix.Length..]),
        _ => error
    };

    public PlayerWindow(
        Channel channel,
        string displayName,
        ResolvedPlayback? playback = null,
        OverlayPreferences? overlayPreferences = null,
        Func<CancellationToken, Task<ResolvedPlayback>>? refreshPlayback = null)
        : this(
            playback ?? new ResolvedPlayback(channel.StreamUrl, null, null),
            displayName,
            channel.LogoUrl,
            overlayPreferences,
            refreshPlayback)
    {
    }

    /// <summary>Used by the EPG guide to play a catch-up stream.</summary>
    public PlayerWindow(
        string streamUrl,
        string title,
        OverlayPreferences? overlayPreferences = null,
        Func<CancellationToken, Task<ResolvedPlayback>>? refreshPlayback = null)
        : this(new ResolvedPlayback(streamUrl, null, null), title, null, overlayPreferences, refreshPlayback)
    {
    }

    public PlayerWindow(
        ResolvedPlayback playback,
        string title,
        string? logoUrl = null,
        OverlayPreferences? overlayPreferences = null,
        Func<CancellationToken, Task<ResolvedPlayback>>? refreshPlayback = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playback.Url);
        _playback = playback;
        _refreshPlayback = refreshPlayback;
        _overlayPreferences = overlayPreferences ?? OverlayPreferences.Default;
        InitializeComponent();

        _status = () => T.Get("Player.Connecting");
        T.LanguageChanged += OnLanguageChanged;
        Title = title;
        ChannelTitle.Text = title;
        ChannelLogo.SetRequest(ChannelLogoImage, new LogoRequest(logoUrl, title));

        VideoHost.Child = new MpvHost(_player);
        _subscription = _player.State.Subscribe(OnPlaybackState);

        _overlayIdleTimer.Interval = OverlayIdleDelay;
        _overlayIdleTimer.Tick += (_, _) => HideOverlayIfIdle();
        _mousePollTimer.Interval = TimeSpan.FromMilliseconds(120);
        _mousePollTimer.Tick += OnMousePoll;
        _clockTimer.Interval = TimeSpan.FromSeconds(1);
        _clockTimer.Tick += (_, _) => UpdateClock();
        ApplyClockPreferences();

        Loaded += OnLoaded;
        LocationChanged += RepositionOverlay;
        SizeChanged += RepositionOverlay;
        StateChanged += OnWindowStateChanged;
    }

    /// <summary>
    /// A Popup is a separate top-level window and WPF does not move it with its owner.
    /// Nudging the offset forces WPF to recompute placement after a move or resize.
    /// </summary>
    private void RepositionOverlay(object? sender, EventArgs e)
    {
        if (!ControlOverlay.IsOpen)
        {
            return;
        }

        var offset = ControlOverlay.HorizontalOffset;
        ControlOverlay.HorizontalOffset = offset - 1;
        ControlOverlay.HorizontalOffset = offset;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        ControlOverlay.IsOpen = WindowState != WindowState.Minimized;
        if (ControlOverlay.IsOpen)
        {
            RepositionOverlay(this, EventArgs.Empty);
            ShowOverlay();
        }
    }

    private void OnMousePoll(object? sender, EventArgs e)
    {
        if (!NativeMethods.GetCursorPos(out var pos))
        {
            return;
        }

        var cursor = new Point(pos.X, pos.Y);
        if (cursor == _lastCursor)
        {
            return;
        }

        _lastCursor = cursor;
        if (WindowState == WindowState.Minimized)
        {
            return;
        }

        var local = PointFromScreen(cursor);
        if (local.X >= 0 && local.Y >= 0 && local.X <= ActualWidth && local.Y <= ActualHeight)
        {
            ShowOverlay();
        }
    }

    /// <summary>
    /// mpv renders into its own child HWND, so neither WPF events nor the HwndHost
    /// WndProc see clicks over the video. A low-level mouse hook does, regardless
    /// of which native window currently owns the mouse.
    /// </summary>
    private nint OnLowLevelMouse(int code, nint wParam, nint lParam)
    {
        try
        {
            if (code >= 0 && wParam.ToInt64() == WmLButtonDown && IsOnVideoArea())
            {
                var now = Environment.TickCount64;
                if (now - _lastHookClickTick <= DoubleClickMs)
                {
                    _lastHookClickTick = 0;
                    Dispatcher.BeginInvoke(ToggleFullscreen);
                }
                else
                {
                    _lastHookClickTick = now;
                }
            }
        }
        catch
        {
            // A hook exception must never break system input.
        }

        return NativeMethods.CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private bool IsOnVideoArea()
    {
        if (WindowState == WindowState.Minimized ||
            !NativeMethods.GetCursorPos(out var pos))
        {
            return false;
        }

        var local = PointFromScreen(new Point(pos.X, pos.Y));
        return local.X >= 0 && local.Y >= 0 &&
               local.X <= ActualWidth &&
               local.Y <= ActualHeight - ControlBar.ActualHeight;
    }

    private void ShowOverlay()
    {
        ControlBar.Visibility = Visibility.Visible;
        UpdateClockVisibility();
        _overlayIdleTimer.Stop();
        _overlayIdleTimer.Start();
    }

    private void HideOverlayIfIdle()
    {
        if (ControlBar.IsMouseOver)
        {
            ShowOverlay();
            return;
        }

        ControlBar.Visibility = Visibility.Collapsed;
        UpdateClockVisibility();
        _overlayIdleTimer.Stop();
    }

    private void ApplyClockPreferences()
    {
        ClockText.FontSize = _overlayPreferences.ClockFontSize;
        UpdateClockVisibility();
        UpdateClock();

        if (_overlayPreferences.ClockEnabled)
        {
            _clockTimer.Start();
        }
    }

    private void UpdateClockVisibility() =>
        ClockBadge.Visibility = _overlayPreferences.ClockEnabled &&
                                ControlBar.Visibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void UpdateClock() =>
        ClockText.Text = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);

    private void OnToggleFullscreen(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (_fullscreen)
        {
            ExitFullscreen();
        }
        else
        {
            EnterFullscreen();
        }

        ShowOverlay();
    }

    private void SetFullscreenButton()
    {
        var label = T.Get(_fullscreen ? "Player.ExitFullscreen" : "Player.Fullscreen");
        FullscreenButton.ToolTip = label;
        AutomationProperties.SetName(FullscreenButton, label);
    }

    private void EnterFullscreen()
    {
        _restoreState = WindowState;
        _restoreStyle = WindowStyle;
        _restoreLeft = Left;
        _restoreTop = Top;
        _restoreWidth = Width;
        _restoreHeight = Height;

        _fullscreen = true;
        WindowStyle = WindowStyle.None;
        WindowState = WindowState.Maximized;
        SetFullscreenButton();
    }

    private void ExitFullscreen()
    {
        _fullscreen = false;
        WindowStyle = _restoreStyle;
        WindowState = _restoreState;
        Left = _restoreLeft;
        Top = _restoreTop;
        Width = _restoreWidth;
        Height = _restoreHeight;
        SetFullscreenButton();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_opened)
        {
            return;
        }

        _opened = true;
        ControlOverlay.IsOpen = true;
        RepositionOverlay(this, EventArgs.Empty);
        if (NativeMethods.GetCursorPos(out var pos))
        {
            _lastCursor = new Point(pos.X, pos.Y);
        }

        _mousePollTimer.Start();
        _mouseHookProc = OnLowLevelMouse;
        _mouseHook = NativeMethods.SetWindowsHookEx(
            WhMouseLl, _mouseHookProc, NativeMethods.GetModuleHandle(null), 0);
        ShowOverlay();

        try
        {
            await StartPlaybackAsync();
        }
        catch (Exception ex)
        {
            var message = T.Get("Common.Error", ex.Message);
            AppLogger.Log(message, ex);
            SetStatus(() => message);
            MessageBox.Show(
                this,
                ex.Message,
                T.Get("Main.PlaybackErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            _stopped = true;
            SetPlaybackButton();
        }
    }

    private async Task StartPlaybackAsync()
    {
        _stopped = false;
        _reportedError = null;
        SetPlaybackButton();
        SetStatus(() => T.Get("Player.Connecting"));

        if (_needsFreshPlayback && _refreshPlayback is not null)
        {
            _playback = await _refreshPlayback(CancellationToken.None);
        }

        await _player.OpenAsync(
            new PlaybackRequest(
                _playback.Url, _playback.UserAgent, _playback.Referer, null, Title),
            CancellationToken.None);
        _needsFreshPlayback = false;
    }

    private async void OnPlayPause(object sender, RoutedEventArgs e)
    {
        var wasStopped = _stopped;
        try
        {
            if (wasStopped)
            {
                await StartPlaybackAsync();
                return;
            }

            var pause = !_paused;
            await _player.SetPausedAsync(pause, CancellationToken.None);
            _paused = pause;
            SetPlaybackButton();
        }
        catch (Exception ex)
        {
            var message = T.Get("Common.Error", ex.Message);
            AppLogger.Log(message, ex);
            SetStatus(() => message);
            if (wasStopped)
            {
                _stopped = true;
                SetPlaybackButton();
            }
        }
    }

    private async void OnStop(object sender, RoutedEventArgs e)
    {
        try
        {
            await _player.StopAsync(CancellationToken.None);
            _stopped = true;
            _needsFreshPlayback = true;
            _paused = false;
            SetPlaybackButton();
            SetStatus(() => T.Get("Player.Stopped"));
        }
        catch (Exception ex)
        {
            var message = T.Get("Common.Error", ex.Message);
            AppLogger.Log(message, ex);
            SetStatus(() => message);
        }
    }

    private async void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded)
        {
            return;
        }

        try
        {
            await _player.SetVolumeAsync(e.NewValue, CancellationToken.None);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao definir volume", ex);
        }
    }

    private void OnPlaybackState(PlaybackState state)
    {
        Dispatcher.Invoke(() =>
        {
            if (state.Error is not null)
            {
                if (!string.Equals(state.Error, _reportedError, StringComparison.Ordinal))
                {
                    AppLogger.Log(state.Error);
                    _reportedError = state.Error;
                }

                var message = T.Get("Common.Error", LocalizePlaybackError(state.Error));
                SetStatus(() => message);
            }
            else if (state.Duration <= TimeSpan.Zero)
            {
                SetStatus(() => T.Get(state.IsPlaying ? "Player.Live" : "Player.LiveStopped"));
            }
            else
            {
                var position = state.Position;
                var duration = state.Duration;
                SetStatus(() => $"{position:hh\\:mm\\:ss} / {duration:hh\\:mm\\:ss}");
            }

            if (_paused != state.IsPaused)
            {
                _paused = state.IsPaused;
                SetPlaybackButton();
            }
        });
    }

    private void SetPlaybackButton()
    {
        object icon;
        string label;
        if (_stopped)
        {
            icon = FindResource("PlayIcon");
            label = T.Get("Player.Play");
        }
        else if (_paused)
        {
            icon = FindResource("PlayIcon");
            label = T.Get("Player.Resume");
        }
        else
        {
            icon = FindResource("PauseIcon");
            label = T.Get("Player.Pause");
        }

        PauseButton.Content = icon;
        PauseButton.ToolTip = label;
        AutomationProperties.SetName(PauseButton, label);
    }

    private void SetStatus(Func<string> message)
    {
        _status = message;
        PlaybackStatus.Text = message();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        PlaybackStatus.Text = _status();
        if (_reportedError is not null)
        {
            PlaybackStatus.Text = T.Get("Common.Error", LocalizePlaybackError(_reportedError));
        }

        SetFullscreenButton();
        SetPlaybackButton();
    }

    /// <summary>Shows the player above its owner instead of leaving it in the background.</summary>
    public void ShowForeground()
    {
        Show();
        Activate();
        Focus();
        Topmost = true;
        Topmost = false;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        T.LanguageChanged -= OnLanguageChanged;
        _overlayIdleTimer.Stop();
        _mousePollTimer.Stop();
        _clockTimer.Stop();
        if (_mouseHook != 0)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = 0;
        }

        _mouseHookProc = null;
        _subscription.Dispose();
        _player.Dispose();
        base.OnClosed(e);
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e) => HandleEscape(e);

    private void OnOverlayKeyDown(object sender, System.Windows.Input.KeyEventArgs e) => HandleEscape(e);

    private void HandleEscape(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape)
        {
            return;
        }

        e.Handled = true;
        if (_fullscreen)
        {
            ExitFullscreen();
            ShowOverlay();
        }
        else
        {
            Close();
        }
    }
}
