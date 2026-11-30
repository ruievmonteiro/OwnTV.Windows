using System.Security.Cryptography;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Sync.Local.Abstractions;

public enum MergeDecision
{
    TakeLocal,
    TakeRemote,
    Tombstone,
    Conflict
}

/// <summary>How an import resolves the one case the deterministic rules cannot: an exact tie.</summary>
public enum MergePolicy
{
    /// <summary>Keep the local variant, as OwnTV_Core's automatic sync does.</summary>
    Merge,

    /// <summary>Replace the tied local fact with the incoming one.</summary>
    Replace,

    /// <summary>Keep both variants under stable, distinct entity keys.</summary>
    KeepBoth
}

public sealed record MergeInput(
    BackupPayload Local,
    BackupPayload Remote,
    IReadOnlySet<BackupSection> AllowedSections,
    long NowUtcMs,
    int TombstoneRetentionDays = 30,
    MergePolicy Policy = MergePolicy.Merge);

public sealed record MergeChange(
    BackupSection Section,
    string EntityKey,
    string? Json,
    EntityVersion Version,
    MergeDecision Decision);

public sealed record MergeConflict(
    BackupSection Section,
    string EntityKey,
    string LocalDeviceId,
    string RemoteDeviceId,
    string Resolution);

public sealed record MergeResult(
    IReadOnlyList<MergeChange> Changes,
    IReadOnlyList<MergeConflict> Conflicts);

/// <summary>Counts the decisions a merge would take, without touching any store.</summary>
public sealed record MergePreview(
    int TakeLocal,
    int AddRemote,
    int Remove,
    int Conflicts,
    IReadOnlyDictionary<BackupSection, int> BySection)
{
    public int Total => TakeLocal + AddRemote + Remove + Conflicts;

    public static MergePreview From(MergeResult result)
    {
        var bySection = new Dictionary<BackupSection, int>();
        var takeLocal = 0;
        var addRemote = 0;
        var remove = 0;
        var conflicts = 0;

        foreach (var change in result.Changes)
        {
            bySection[change.Section] = bySection.GetValueOrDefault(change.Section) + 1;
            switch (change.Decision)
            {
                case MergeDecision.TakeLocal:
                    takeLocal++;
                    break;
                case MergeDecision.TakeRemote:
                    addRemote++;
                    break;
                case MergeDecision.Tombstone:
                    remove++;
                    break;
                case MergeDecision.Conflict:
                    conflicts++;
                    break;
            }
        }

        return new MergePreview(takeLocal, addRemote, remove, conflicts, bySection);
    }
}

/// <summary>Builds the payload another peer (or the local store) receives from a merge.</summary>
public static class MergeResults
{
    public static BackupPayload ToPayload(this MergeResult result, int schemaVersion) =>
        new(
            schemaVersion,
            result.Changes
                .GroupBy(change => change.Section)
                .ToDictionary(
                    group => group.Key,
                    group => new SectionData(
                        group.Key,
                        group.Select(change => new Fact(
                            change.EntityKey,
                            change.Json ?? "{}",
                            change.Version.UpdatedAtUtcMs,
                            change.Version.DeviceId,
                            change.Version.Deleted))
                            .ToArray()),
                    EqualityComparer<BackupSection>.Default),
            new Dictionary<string, byte[]>(StringComparer.Ordinal));

    /// <summary>Stable suffix used by <see cref="MergePolicy.KeepBoth"/>.</summary>
    public static string ConflictAlias(string entityKey, string deviceId, string json)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json)))[..12];
        return entityKey + "~" + deviceId + "-" + hash;
    }
}

/// <summary>
/// Pure merge engine: newer stamp wins, deviceId breaks ties,
/// a tombstone with an equal or newer stamp wins over a live fact.
/// No I/O, no clock access, no dependencies on the wire protocol.
/// </summary>
public interface IMergeEngine
{
    MergeResult Merge(MergeInput input);

    MergePreview Preview(MergeInput input) => MergePreview.From(Merge(input));
}
