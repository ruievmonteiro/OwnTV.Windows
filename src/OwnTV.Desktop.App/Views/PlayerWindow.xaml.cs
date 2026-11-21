using System.Windows;
using System.Windows.Automation;
using OwnTV.Application;
using OwnTV.Application.Ports;
using OwnTV.Core.Domain;
using OwnTV.Player.Mpv;

namespace OwnTV.Desktop.App.Views;

public partial class PlayerWindow : Window
{
    private readonly MpvPlayer _player = new();
    private readonly ResolvedPlayback _playback;
    private readonly IDisposable _subscription;
    private bool _opened;
    private bool _paused;
    private bool _stopped;
    private string? _reportedError;

    public PlayerWindow(Channel channel, string displayName, ResolvedPlayback? playback = null)
        : this(playback ?? new ResolvedPlayback(channel.StreamUrl, null, null), displayName, channel.LogoUrl)
    {
    }

    /// <summary>Used by the EPG guide to play a catch-up stream.</summary>
    public PlayerWindow(string streamUrl, string title)
        : this(new ResolvedPlayback(streamUrl, null, null), title, null)
    {
    }

    public PlayerWindow(ResolvedPlayback playback, string title, string? logoUrl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playback.Url);
        _playback = playback;
        InitializeComponent();

        Title = title;
        ChannelTitle.Text = title;
        ChannelLogo.SetRequest(ChannelLogoImage, new LogoRequest(logoUrl, title));

        VideoHost.Child = new MpvHost(_player);
        _subscription = _player.State.Subscribe(OnPlaybackState);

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
        }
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

        try
        {
            await StartPlaybackAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao iniciar reprodução", ex);
            PlaybackStatus.Text = $"Erro: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Falha de reprodução", MessageBoxButton.OK, MessageBoxImage.Error);
            _stopped = true;
            SetPlaybackButton();
        }
    }

    private Task StartPlaybackAsync()
    {
        _stopped = false;
        _reportedError = null;
        SetPlaybackButton();
        PlaybackStatus.Text = "A ligar…";
        return _player.OpenAsync(
            new PlaybackRequest(
                _playback.Url, _playback.UserAgent, _playback.Referer, null, Title),
            CancellationToken.None);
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
            AppLogger.Log("Falha ao controlar reprodução", ex);
            PlaybackStatus.Text = $"Erro: {ex.Message}";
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
            _paused = false;
            SetPlaybackButton();
            PlaybackStatus.Text = "Parado.";
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao parar", ex);
            PlaybackStatus.Text = $"Erro: {ex.Message}";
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

                PlaybackStatus.Text = $"Erro: {state.Error}";
            }
            else if (state.Duration <= TimeSpan.Zero)
            {
                PlaybackStatus.Text = state.IsPlaying ? "Em direto" : "Em direto · parado";
            }
            else
            {
                PlaybackStatus.Text = $"{state.Position:hh\\:mm\\:ss} / {state.Duration:hh\\:mm\\:ss}";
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
            label = "Reproduzir";
        }
        else if (_paused)
        {
            icon = FindResource("PlayIcon");
            label = "Continuar";
        }
        else
        {
            icon = FindResource("PauseIcon");
            label = "Pausa";
        }

        PauseButton.Content = icon;
        PauseButton.ToolTip = label;
        AutomationProperties.SetName(PauseButton, label);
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
        _subscription.Dispose();
        _player.Dispose();
        base.OnClosed(e);
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            Close();
        }
    }
}
