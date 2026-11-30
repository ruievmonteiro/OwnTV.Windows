namespace OwnTV.Application.Ports;

public sealed record PlaybackRequest(
    string Url,
    string? UserAgent,
    string? Referer,
    long? StartPositionSeconds,
    string? Title,
    bool IsLive = false,
    string? HttpProxy = null);

public sealed record PlaybackState(
    bool IsPlaying,
    bool IsPaused,
    TimeSpan Position,
    TimeSpan Duration,
    int Width,
    int Height,
    string? Error,
    bool EndReached = false);

/// <summary>Player preferences persisted as general settings and applied to the native engine.</summary>
public sealed record PlayerSettings(
    string Aspect,
    int ZoomPercent,
    int BrightnessPercent,
    int Fps,
    bool PreferSdr,
    string AudioTrack,
    bool Passthrough,
    bool VolumeBoost,
    string SubtitleTrack,
    int SubtitleSizePercent,
    string SubtitleFont,
    string SubtitleColor,
    int SubtitlePosition,
    int SubtitleBackgroundPercent,
    int Volume,
    string LatencyProfile,
    string LiveLatency = "balanced",
    int LiveCustomSecs = 8,
    int LivePrerollSecs = 0)
{
    public static PlayerSettings Default { get; } = new(
        "fit", 100, 50, 0, false, "auto", false, false, "auto",
        100, "sans-serif", "#FFFFFF", 100, 0, 100, "low",
        "balanced", 8, 0);
}

/// <summary>Application-facing port. Implemented by OwnTV.Player.Mpv.</summary>
public interface IPlaybackService
{
    /// <summary>HWND of the native child window supplied by the WPF host.</summary>
    nint HostHandle { get; set; }

    IObservable<PlaybackState> State { get; }
    Task ApplySettingsAsync(PlayerSettings settings, CancellationToken ct);
    Task OpenAsync(PlaybackRequest request, CancellationToken ct);
    Task StopAsync(CancellationToken ct);
    Task SetPausedAsync(bool paused, CancellationToken ct);
    Task SeekAsync(long seconds, CancellationToken ct);
    Task SeekToAsync(long seconds, CancellationToken ct);
    Task SetVolumeAsync(double volume, CancellationToken ct);
}
