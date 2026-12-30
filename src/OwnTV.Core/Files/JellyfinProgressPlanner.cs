namespace OwnTV.Core.Files;

/// <summary>Catalog row kinds a Jellyfin progress pull can move (Core <c>MediaType</c> subset).</summary>
public enum JellyfinPullKind
{
    Movie,
    Episode,
    Series,
}

/// <summary>
/// One server resume/watched state mapped onto a catalog row (Core
/// <c>JellyfinProgress.Pulled</c>): <see cref="PositionMs"/> already has the watched rule applied
/// (played with no position counts as finished at <see cref="DurationMs"/>).
/// </summary>
public sealed record JellyfinPulledProgress(
    JellyfinPullKind Kind,
    long ItemId,
    long? SeriesId,
    long PositionMs,
    long DurationMs,
    long AtMs);

/// <summary>
/// Pure port of Core's <c>planPull</c> (<c>JellyfinProgress.kt</c>): a resume point or watched
/// mark is taken from the server only when the server's moment is newer than the stored one and
/// nothing deleted it on this device since. The show's own history row carries its newest
/// episode, once. Callers supply the stored timestamps and the two predicates; this decides.
/// </summary>
public static class JellyfinProgressPlanner
{
    public static (IReadOnlyList<JellyfinPulledProgress> Progress, IReadOnlyList<(JellyfinPullKind Kind, long ItemId, long AtMs)> History)
        PlanPull(
            IReadOnlyList<JellyfinPulledProgress> pulled,
            IReadOnlyDictionary<(JellyfinPullKind Kind, long ItemId), long> storedProgress,
            IReadOnlyDictionary<(JellyfinPullKind Kind, long ItemId), long> storedHistory,
            Func<JellyfinPullKind, bool> savesHistory,
            Func<string, JellyfinPullKind, long, long, bool> deletedSince)
    {
        ArgumentNullException.ThrowIfNull(pulled);
        ArgumentNullException.ThrowIfNull(storedProgress);
        ArgumentNullException.ThrowIfNull(storedHistory);
        ArgumentNullException.ThrowIfNull(savesHistory);
        ArgumentNullException.ThrowIfNull(deletedSince);

        var progress = pulled
            .Where(row => row.AtMs > (storedProgress.TryGetValue((row.Kind, row.ItemId), out var stored) ? stored : long.MinValue)
                && !deletedSince("prog", row.Kind, row.ItemId, row.AtMs))
            .ToList();

        var history = new List<(JellyfinPullKind, long, long)>();
        var historyRows = pulled.Where(row => savesHistory(row.Kind)).ToList();
        foreach (var row in historyRows)
        {
            if (row.AtMs > (storedHistory.TryGetValue((row.Kind, row.ItemId), out var stored) ? stored : long.MinValue)
                && !deletedSince("his", row.Kind, row.ItemId, row.AtMs))
            {
                history.Add((row.Kind, row.ItemId, row.AtMs));
            }
        }

        if (savesHistory(JellyfinPullKind.Series))
        {
            foreach (var group in historyRows
                         .Where(row => row.SeriesId is not null)
                         .GroupBy(row => row.SeriesId!.Value))
            {
                var showId = group.Key;
                var at = group.Max(row => row.AtMs);
                if (at > (storedHistory.TryGetValue((JellyfinPullKind.Series, showId), out var stored) ? stored : long.MinValue)
                    && !deletedSince("his", JellyfinPullKind.Series, showId, at))
                {
                    history.Add((JellyfinPullKind.Series, showId, at));
                }
            }
        }

        return (progress, history);
    }
}
