using System.Windows;
using OwnTV.Application;
using OwnTV.Application.Ports;
using OwnTV.Core.Domain;
using OwnTV.Player.Mpv;

namespace OwnTV.Desktop.App.Views;

public partial class PlayerWindow : Window
{
    private readonly MpvPlayer _player = new();
    private readonly Channel _channel;
    private readonly IDisposable _subscription;
    private bool _opened;

    public PlayerWindow(Channel channel, string displayName)
    {
        _channel = channel;
        InitializeComponent();

        Title = displayName;
        ChannelTitle.Text = displayName;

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
                new PlaybackRequest(_channel.StreamUrl, null, null, null, _channel.Name),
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
