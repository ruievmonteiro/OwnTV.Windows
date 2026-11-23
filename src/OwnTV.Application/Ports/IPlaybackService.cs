namespace OwnTV.Application.Ports;

public sealed record PlaybackRequest(
    string Url,
    string? UserAgent,
    string? Referer,
    long? StartPositionSeconds,
    string? Title);

public sealed record PlaybackState(
    bool IsPlaying,
    bool IsPaused,
    TimeSpan Position,
    TimeSpan Duration,
    int Width,
    int Height,
    string? Error,
    bool EndReached = false);

/// <summary>Application-facing port. Implemented by OwnTV.Player.Mpv.</summary>
public interface IPlaybackService
{
    /// <summary>HWND of the native child window supplied by the WPF host.</summary>
    nint HostHandle { get; set; }

    IObservable<PlaybackState> State { get; }
    Task OpenAsync(PlaybackRequest request, CancellationToken ct);
    Task StopAsync(CancellationToken ct);
    Task SetPausedAsync(bool paused, CancellationToken ct);
    Task SeekAsync(long seconds, CancellationToken ct);
    Task SetVolumeAsync(double volume, CancellationToken ct);
}
