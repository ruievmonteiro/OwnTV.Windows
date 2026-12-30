namespace OwnTV.Core.Playback;

/// <summary>
/// Live-edge resume after a pause, ported from OwnTV_Core's <c>LiveResume</c>: playing a live
/// channel after a long pause goes back to the live edge instead of resuming the old buffer.
/// A catch-up archive (or any saved copy) is meant to be continued where it was paused and never jumps.
/// </summary>
public static class LiveResumePolicy
{
    public const long LiveEdgeAfterPauseMs = 60_000;

    /// <summary>
    /// <paramref name="pausedAtTicks"/> is 0 when nothing paused this load; ticks are an opaque
    /// monotonic millisecond clock (the caller's is fine).
    /// </summary>
    public static bool BackToLiveEdge(bool live, bool fromSavedCopy, long pausedAtTicks, long nowTicks) =>
        live && !fromSavedCopy && pausedAtTicks > 0 &&
        nowTicks - pausedAtTicks > LiveEdgeAfterPauseMs;
}
