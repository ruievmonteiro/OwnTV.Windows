namespace OwnTV.Core.Playback;

/// <summary>
/// No-progress stall detection, ported from Core's mpv live watchdog
/// (<c>OwnTVPlayer</c> LIVE_STALL_POLL_MS × LIVE_STALL_LIMIT = 10 s of frozen time-pos while
/// playing, outside user pause/seek/initial load). Pure predicate over a load snapshot: the
/// engine tracks last-progress ticks and asks here; recovery itself stays with the existing
/// reconnect seams (live policy / VOD drop reload), which own their budgets.
/// </summary>
public static class StallDetectionPolicy
{
    /// <summary>Core normal-tier verdict time: 4 polls × 2 500 ms.</summary>
    public const long DefaultThresholdMs = 10_000;

    /// <summary>
    /// Whether playback is stalled: a loaded, already-playing stream whose position has not
    /// advanced for at least <paramref name="thresholdMs"/>. Never fires for a user pause, an
    /// in-progress seek, the initial load (before first progress), after natural end, or when
    /// nothing is loaded / the load was superseded (callers gate on generation).
    /// </summary>
    /// <param name="frozenSinceMs">Monotonic ms when the position last advanced; null when it just advanced.</param>
    public static bool IsStalled(
        bool hasFile,
        bool everPlayed,
        bool isUserPaused,
        bool isSeeking,
        bool endReached,
        long? frozenSinceMs,
        long nowMs,
        long thresholdMs = DefaultThresholdMs)
    {
        if (!hasFile || !everPlayed || isUserPaused || isSeeking || endReached || frozenSinceMs is null)
        {
            return false;
        }

        return nowMs - frozenSinceMs.Value >= thresholdMs;
    }
}
