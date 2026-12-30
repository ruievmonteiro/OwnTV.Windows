using OwnTV.Core.Playback;

namespace OwnTV.Application.Ports;

/// <summary>Optional VOD metadata used only by read-only, client-side skip lookups.</summary>
public enum SkipKind
{
    Intro,
    Recap,
    Credits,
    Preview,
}

public sealed record SkipSegment(SkipKind Kind, long StartMs, long EndMs);

/// <summary>New F3 members are optional so F0–F2 callers keep compiling unchanged.</summary>
public sealed record PlaybackRequest(
    string Url,
    string? UserAgent,
    string? Referer,
    long? StartPositionSeconds,
    string? Title,
    bool IsLive = false,
    string? HttpProxy = null,
    double? Speed = null,
    string? DrmScheme = null,
    int? TmdbId = null,
    int? Season = null,
    int? Episode = null,
    /// <summary>Per-item <c>Key: Value</c> headers (M3U/EXTVLCOPT); the item's User-Agent/Referer win over the scalars above.</summary>
    string? HttpHeaders = null,
    /// <summary>
    /// Catch-up/timeshift archive: a finite, seekable programme even though <see cref="IsLive"/>
    /// stays true for buffering/reconnect purposes. Live-edge playback (the default) is not seekable.
    /// </summary>
    bool IsArchive = false,
    /// <summary>Remembered audio language for this item+profile (<c>playback_prefs.audioLang</c>),
    /// applied by the engine once the track list is known; null follows the global default.</summary>
    string? PreferredAudioLang = null,
    /// <summary>Remembered subtitle language for this item+profile, or <c>"off"</c> when the
    /// user last turned subtitles off for this item; null follows the global default.</summary>
    string? PreferredSubtitleLang = null);

public sealed record PlaybackState(
    bool IsPlaying,
    bool IsPaused,
    TimeSpan Position,
    TimeSpan Duration,
    int Width,
    int Height,
    string? Error,
    bool EndReached = false,
    string Engine = "mpv",
    double Speed = 1.0,
    string? StartRung = null,
    string? BufferInfo = null,
    StreamInfo? Info = null,
    /// <summary>mpv is filling its cache (<c>paused-for-cache</c>); playback will resume by itself.</summary>
    bool IsBuffering = false,
    /// <summary>
    /// Monotonic ms when the position last advanced, set once the no-progress watchdog fires
    /// (Core <c>stalledSinceMs</c>); null while progress is being made.
    /// </summary>
    long? StalledSinceMs = null);

/// <summary>What the single mpv engine can do. There is no second engine to advertise.</summary>
public sealed record PlaybackCapabilities(
    string Engine = "mpv",
    bool SupportsSpeed = true,
    bool SupportsSkipSegments = true,
    bool SupportsTimeshift = true,
    bool SupportsDrm = false,
    bool SupportsSubtitleTiming = true);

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
    int LivePrerollSecs = 0,
    double Speed = 1.0,
    string SubtitlePositionAnchor = "default",
    int SubtitleOpacityPercent = -1)
{
    public static PlayerSettings Default { get; } = new(
        "fit", 100, 50, 0, false, "auto", false, false, "auto",
        100, "sans-serif", "", 100, -1, 100, "low",
        "balanced", 8, 0, PlaybackSpeed.Default, "default", -1);
}

/// <summary>Application-facing port. Implemented by OwnTV.Player.Mpv.</summary>
public interface IPlaybackService
{
    /// <summary>HWND of the native child window supplied by the WPF host.</summary>
    nint HostHandle { get; set; }

    PlaybackCapabilities Capabilities { get; }
    IObservable<PlaybackState> State { get; }
    Task ApplySettingsAsync(PlayerSettings settings, CancellationToken ct);
    Task OpenAsync(PlaybackRequest request, CancellationToken ct);
    Task StopAsync(CancellationToken ct);
    Task SetPausedAsync(bool paused, CancellationToken ct);
    Task SeekAsync(long seconds, CancellationToken ct);
    Task SeekToAsync(long seconds, CancellationToken ct);
    Task SetVolumeAsync(double volume, CancellationToken ct);
    Task SetSpeedAsync(double rate, CancellationToken ct);
    Task SetSkipSegmentsAsync(IReadOnlyList<SkipSegment> segments, CancellationToken ct);
    Task SetSubtitleDelayAsync(int milliseconds, CancellationToken ct);
    Task SetSubtitleTrackAsync(string id, CancellationToken ct);
    Task<IReadOnlyList<SubtitleTrackInfoPort>> GetSubtitleTracksAsync(CancellationToken ct);
}

/// <summary>
/// A subtitle track exposed by the current stream. <see cref="Lang"/>/<see cref="Codec"/> are the
/// stable identity a remembered choice is stored by (Core <c>playback_prefs</c> languages);
/// <see cref="Id"/> is this load's engine id and is never persisted.
/// </summary>
public sealed record SubtitleTrackInfoPort(
    string Id,
    string Label,
    string? Lang = null,
    string? Codec = null,
    bool Selected = false,
    bool IsImage = false);
