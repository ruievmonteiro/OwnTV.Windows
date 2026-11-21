namespace OwnTV.Application.Ports;

public enum SyncStage
{
    Idle,
    Discovering,
    Pairing,
    Negotiating,
    Exporting,
    Merging,
    Importing,
    Done,
    Failed
}

public sealed record SyncStatus(SyncStage Stage, string DeviceId, string? Message);

public sealed record SyncReport(
    string DeviceId,
    bool Success,
    int AppliedChanges,
    int Conflicts,
    DateTimeOffset FinishedAtUtc,
    string? Error);

/// <summary>Application-facing port. Implemented by OwnTV.Sync.Local.</summary>
public interface ISyncCoordinator
{
    IObservable<SyncStatus> Status { get; }
    Task<SyncReport> RunOnceAsync(CancellationToken ct);
    Task StartBackgroundAsync(CancellationToken ct);
    Task StopBackgroundAsync();
}
