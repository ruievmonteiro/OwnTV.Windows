namespace OwnTV.Core.Ports;

/// <summary>
/// Persistence port for replicated facts. Owned by Core, implemented by Infrastructure.Storage,
/// consumed by Sync.Local. Keeps the sync engine independent from SQLite.
/// </summary>
public interface ISyncPayloadStore
{
    Task<BackupPayload> ExportAsync(CancellationToken ct);
    Task ApplyAsync(BackupPayload payload, CancellationToken ct);
}
