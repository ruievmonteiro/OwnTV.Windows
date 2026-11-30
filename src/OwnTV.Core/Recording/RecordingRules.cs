using OwnTV.Core.Playback;

namespace OwnTV.Core.Recording;

/// <summary>
/// Arithmetic and safety rules for HTTP capture, kept apart from I/O so each one is testable
/// without a network, a disk or a clock.
/// </summary>
public static class RecordingRules
{
    /// <summary>Free space may never fall below 500 MB. No eviction of downloads or other captures.</summary>
    public const long ReserveBytes = 500L * 1024L * 1024L;

    /// <summary>A shorter capture is a failed capture, not a recording.</summary>
    public const long MinimumBytes = 32L * 1024L;

    /// <summary>HTTP 458 means the provider's session is already in use.</summary>
    public const int SessionLimitCode = 458;

    public static bool CanCapture(DrmScheme scheme) => scheme == DrmScheme.None;

    public static bool HasEnoughSpace(long freeBytes) => freeBytes > ReserveBytes;

    public static bool IsUsable(long bytes) => bytes >= MinimumBytes;

    public static bool ShouldStop(long nowUtcMs, long endUtcMs) => nowUtcMs >= endUtcMs;
}
