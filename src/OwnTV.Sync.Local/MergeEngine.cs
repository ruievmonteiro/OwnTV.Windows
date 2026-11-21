using OwnTV.Core.Ports;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local;

/// <summary>
/// Deterministic two-way merge. Both peers run the same comparison, so they converge
/// on the same winner without a separate authority.
/// </summary>
public sealed class MergeEngine : IMergeEngine
{
    private const long DayMs = 24 * 60 * 60 * 1000L;

    public MergeResult Merge(MergeInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var changes = new List<MergeChange>();
        var conflicts = new List<MergeConflict>();
        var cutoffMs = input.NowUtcMs - (input.TombstoneRetentionDays * DayMs);

        var sections = new HashSet<BackupSection>(input.Local.Sections.Keys);
        sections.UnionWith(input.Remote.Sections.Keys);

        foreach (var section in sections)
        {
            if (!input.AllowedSections.Contains(section))
            {
                continue;
            }

            var localFacts = Index(input.Local.Sections, section);
            var remoteFacts = Index(input.Remote.Sections, section);

            // Local facts (including ties) are examined first so the winner is reported once.
            foreach (var (key, localFact) in localFacts)
            {
                if (!remoteFacts.TryGetValue(key, out var remoteFact))
                {
                    if (!IsPrunedTombstone(localFact, cutoffMs))
                    {
                        changes.Add(Change(section, localFact, MergeDecision.TakeLocal));
                    }

                    continue;
                }

                if (HasUnresolvableTie(localFact, remoteFact))
                {
                    conflicts.Add(new MergeConflict(
                        section,
                        key,
                        localFact.DeviceId,
                        remoteFact.DeviceId,
                        "identical stamp and device, kept local"));
                    changes.Add(Change(section, localFact, MergeDecision.Conflict));
                    continue;
                }

                var localWins = Compare(localFact, remoteFact) >= 0;
                var winner = localWins ? localFact : remoteFact;
                if (IsPrunedTombstone(winner, cutoffMs))
                {
                    continue;
                }

                changes.Add(Change(
                    section,
                    winner,
                    winner.Deleted
                        ? MergeDecision.Tombstone
                        : localWins ? MergeDecision.TakeLocal : MergeDecision.TakeRemote));
            }

            foreach (var (key, remoteFact) in remoteFacts)
            {
                if (localFacts.ContainsKey(key) || IsPrunedTombstone(remoteFact, cutoffMs))
                {
                    continue;
                }

                changes.Add(Change(section, remoteFact, MergeDecision.TakeRemote));
            }
        }

        return new MergeResult(changes, conflicts);
    }

    private static Dictionary<string, Fact> Index(
        IReadOnlyDictionary<BackupSection, SectionData> sections,
        BackupSection section)
    {
        var result = new Dictionary<string, Fact>(StringComparer.Ordinal);
        if (!sections.TryGetValue(section, out var data))
        {
            return result;
        }

        foreach (var fact in data.Facts)
        {
            result.TryAdd(fact.EntityKey, fact);
        }

        return result;
    }

    /// <summary>Newer stamp wins; equal stamps go to the tombstone; remaining ties by device id.</summary>
    private static int Compare(Fact left, Fact right)
    {
        var byStamp = left.UpdatedAtUtcMs.CompareTo(right.UpdatedAtUtcMs);
        if (byStamp != 0)
        {
            return byStamp;
        }

        if (left.Deleted != right.Deleted)
        {
            return left.Deleted ? 1 : -1;
        }

        return string.CompareOrdinal(left.DeviceId, right.DeviceId);
    }

    private static bool HasUnresolvableTie(Fact left, Fact right) =>
        left.UpdatedAtUtcMs == right.UpdatedAtUtcMs &&
        string.Equals(left.DeviceId, right.DeviceId, StringComparison.Ordinal) &&
        left.Deleted == right.Deleted &&
        !string.Equals(left.Json, right.Json, StringComparison.Ordinal);

    private static bool IsPrunedTombstone(Fact fact, long cutoffMs) =>
        fact.Deleted && fact.UpdatedAtUtcMs < cutoffMs;

    private static MergeChange Change(BackupSection section, Fact fact, MergeDecision decision) =>
        new(
            section,
            fact.EntityKey,
            fact.Deleted ? null : fact.Json,
            new OwnTV.Core.Domain.EntityVersion(fact.UpdatedAtUtcMs, fact.DeviceId, fact.Deleted),
            decision);
}
