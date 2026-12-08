namespace OwnTV.Core.Domain;

/// <summary>Pure lazy-episode cache policy from OwnTV_Core.</summary>
public static class VodEpisodeMerge
{
    public const long EpisodeCacheTtlMs = 6 * 60 * 60 * 1000;

    public static bool ShouldRefreshEpisodes(int cachedCount, long episodesSyncedAt, long nowMs, long ttlMs = EpisodeCacheTtlMs)
    {
        if (cachedCount <= 0) return true;
        if (episodesSyncedAt <= 0) return true;
        var age = nowMs - episodesSyncedAt;
        return age < 0 || age >= ttlMs;
    }

    public static VodEpisodeMergePlan Plan(IReadOnlyList<VodEpisode> existing, IReadOnlyList<VodEpisode> incoming)
    {
        var byKey = new Dictionary<string, VodEpisode>(StringComparer.Ordinal);
        var duplicateIds = new List<string>();
        foreach (var row in existing)
        {
            if (!byKey.TryAdd(row.MergeKey(), row))
            {
                duplicateIds.Add(row.NativeId);
            }
        }

        var inserts = new List<VodEpisode>();
        var updates = new List<VodEpisode>();
        var kept = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in incoming)
        {
            var key = row.MergeKey();
            if (!byKey.TryGetValue(key, out var current))
            {
                inserts.Add(row);
            }
            else
            {
                kept.Add(current.NativeId);
                var merged = row with { NativeId = current.NativeId, AirDate = row.AirDate ?? current.AirDate };
                if (merged != current)
                {
                    updates.Add(merged);
                }
            }
        }

        var duplicateIdSet = duplicateIds.ToHashSet(StringComparer.Ordinal);
        var deleteIds = duplicateIds
            .Concat(existing
                .Select(row => row.NativeId)
                .Where(id => !kept.Contains(id) && !duplicateIdSet.Contains(id)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return new VodEpisodeMergePlan(inserts, updates, deleteIds);
    }

    private static string MergeKey(this VodEpisode episode) =>
        !string.IsNullOrWhiteSpace(episode.NativeId)
            ? episode.NativeId
            : $"s{episode.SeasonNumber}e{episode.EpisodeNumber}";
}

public sealed record VodEpisodeMergePlan(
    IReadOnlyList<VodEpisode> Inserts,
    IReadOnlyList<VodEpisode> Updates,
    IReadOnlyList<string> DeleteIds);
