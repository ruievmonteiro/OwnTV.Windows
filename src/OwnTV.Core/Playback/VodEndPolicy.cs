namespace OwnTV.Core.Playback;

/// <summary>
/// VOD end-of-stream decisions, ported from OwnTV_Core's <c>OwnTVPlayer.reachedEnd</c> and
/// <c>FilmNetwork.nextReconnect</c>: a natural finish is distinct from a mid-stream drop, and a
/// dropped film reopens from its position within a small budget that a minute of playback earns back.
/// </summary>
public static class VodEndPolicy
{
    /// <summary>How close to the duration still counts as "finished".</summary>
    public const long EndToleranceMs = 8_000;

    /// <summary>Playback since the last reopen that gives the reconnect budget back.</summary>
    public const long HealthyMs = 60_000;

    /// <summary>
    /// Whether the item finished rather than dropping mid-stream. The tolerance is capped at a
    /// quarter of the item so a short clip is not "complete" the instant it opens; an unknown
    /// duration never counts as finished.
    /// </summary>
    public static bool ReachedEnd(long durationMs, long positionMs)
    {
        if (durationMs <= 0)
        {
            return false;
        }

        var tolerance = Math.Min(EndToleranceMs, durationMs / 4);
        return positionMs >= durationMs - tolerance;
    }

    /// <summary>
    /// Whether a film that dropped at <paramref name="positionMs"/> may be reopened, as the new
    /// count of attempts used — or null when <paramref name="budget"/> is spent. A minute of
    /// playback since the last reopen starts the count again.
    /// </summary>
    public static int? NextReconnect(int used, long lastAtPositionMs, long positionMs, int budget)
    {
        var counted = used > 0 && positionMs - lastAtPositionMs >= HealthyMs ? 0 : used;
        return counted < budget ? counted + 1 : null;
    }
}
