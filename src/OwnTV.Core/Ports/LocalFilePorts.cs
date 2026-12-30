using OwnTV.Core.Files;

namespace OwnTV.Core.Ports;

/// <summary>
/// Local-file resume positions per profile (Core <c>LocalFileProgressStore</c> over Room
/// <c>local_file_progress</c>). Implemented by the mobile-parity store in Infrastructure.
/// </summary>
public interface ILocalFileProgressStore
{
    /// <summary>Live rows for one profile inside the retention window, keyed by file path.</summary>
    Task<IReadOnlyDictionary<string, LocalFileProgress>> ObserveAsync(long profileId, CancellationToken ct);

    /// <summary>
    /// Saves one sample with the Core rules: near-start and near-end positions delete the row
    /// instead of storing it.
    /// </summary>
    Task SaveAsync(LocalFileProgress progress, CancellationToken ct);

    /// <summary>Deletes the progress of one file for one profile.</summary>
    Task DeletedAsync(long profileId, string path, CancellationToken ct);
}
