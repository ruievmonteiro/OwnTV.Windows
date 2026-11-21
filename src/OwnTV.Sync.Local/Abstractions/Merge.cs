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

public sealed record MergeInput(
    BackupPayload Local,
    BackupPayload Remote,
    IReadOnlySet<BackupSection> AllowedSections,
    long NowUtcMs,
    int TombstoneRetentionDays = 30);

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

/// <summary>
/// Pure merge engine: newer stamp wins, deviceId breaks ties,
/// a tombstone with an equal or newer stamp wins over a live fact.
/// No I/O, no clock access, no dependencies on the wire protocol.
/// </summary>
public interface IMergeEngine
{
    MergeResult Merge(MergeInput input);
}
