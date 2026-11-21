using System.Windows;
using OwnTV.Application;
using OwnTV.Application.Ports;
using OwnTV.Player.Mpv;

namespace OwnTV.Desktop.App.Views;

public partial class MpvSpikeWindow : Window
{
    private readonly IPlaybackService _playback;
    private readonly IDisposable _subscription;

    public MpvSpikeWindow()
    {
        _playback = new MpvPlayer();
        InitializeComponent();

        VideoBorder.Child = new MpvHost(_playback);
        _subscription = _playback.State.Subscribe(OnPlaybackState);
    }

    private void OnPlaybackState(PlaybackState state)
    {
        Dispatcher.Invoke(() =>
        {
            Status.Text = state.Error is not null
                ? $"Error: {state.Error}"
                : $"Playing={state.IsPlaying} Paused={state.IsPaused} " +
                  $"Position={state.Position:hh\\:mm\\:ss} Duration={state.Duration:hh\\:mm\\:ss} " +
                  $"Video={state.Width}x{state.Height}";
        });
    }

    private async void OnPlay(object sender, RoutedEventArgs e)
    {
        try
        {
            Status.Text = "Loading...";
            await _playback.OpenAsync(
                new PlaybackRequest(UrlBox.Text.Trim(), null, null, null, "M0 spike"),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            Status.Text = $"Error: {ex.Message}";
        }
    }

    private async void OnStop(object sender, RoutedEventArgs e)
    {
        try
        {
            await _playback.StopAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Status.Text = $"Error: {ex.Message}";
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _subscription.Dispose();
        (_playback as IDisposable)?.Dispose();
        base.OnClosed(e);
    }
}
