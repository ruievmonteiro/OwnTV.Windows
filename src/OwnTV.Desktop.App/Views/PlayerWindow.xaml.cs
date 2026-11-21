using System.Windows;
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

    public PlayerWindow(Channel channel, string displayName, ResolvedPlayback? playback = null)
        : this(playback ?? new ResolvedPlayback(channel.StreamUrl, null, null), displayName)
    {
    }

    /// <summary>Used by the EPG guide to play a catch-up stream.</summary>
    public PlayerWindow(string streamUrl, string title)
        : this(new ResolvedPlayback(streamUrl, null, null), title)
    {
    }

    public PlayerWindow(ResolvedPlayback playback, string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playback.Url);
        _playback = playback;
        InitializeComponent();

        Title = title;
        ChannelTitle.Text = title;

        VideoHost.Child = new MpvHost(_player);
        _subscription = _player.State.Subscribe(OnPlaybackState);

        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_opened)
        {
            return;
        }

        _opened = true;

        try
        {
            PlaybackStatus.Text = "A ligar…";
            await _player.OpenAsync(
                new PlaybackRequest(
                    _playback.Url, _playback.UserAgent, _playback.Referer, null, Title),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Falha de reprodução", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
        }
    }

    private void OnPlaybackState(PlaybackState state)
    {
        Dispatcher.Invoke(() =>
        {
            PlaybackStatus.Text = state.Error is not null
                ? $"Erro: {state.Error}"
                : $"{state.Position:hh\\:mm\\:ss} / {state.Duration:hh\\:mm\\:ss}";
        });
    }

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
