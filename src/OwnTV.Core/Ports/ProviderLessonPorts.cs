namespace OwnTV.Core.Ports;

/// <summary>
/// Persistence seam for panel-wide provider lessons learned by the playback ladder
/// (Core's <c>ProviderLessonStore</c>: device-local, one text blob, never backed up or
/// synced, written by one build and read only by the same one). The blob's contents belong
/// to the player; implementations only store it. Null store = session-only lessons.
/// </summary>
public interface IProviderLessonStore
{
    /// <summary>The stored blob, or null/empty when nothing is stored.</summary>
    Task<string?> LoadAsync(CancellationToken ct = default);

    /// <summary>Replace the stored blob.</summary>
    Task SaveAsync(string text, CancellationToken ct = default);
}
