using OwnTV.Core.Domain;

namespace OwnTV.Core.Ports;

public interface IProfileRepository
{
    Task<Profile?> CurrentAsync(CancellationToken ct);
    Task<Profile> GetAsync(long id, CancellationToken ct);
    Task<IReadOnlyList<Profile>> ListAsync(CancellationToken ct);
    Task<Profile> CreateAsync(string name, bool isKids, string? pinHash, CancellationToken ct);
    Task UpdateAsync(long id, string name, bool isKids, string? pinHash, CancellationToken ct);
    Task SetCurrentAsync(long id, CancellationToken ct);
    Task DeleteAsync(long id, CancellationToken ct);
}

public interface ISourceRepository
{
    Task<IReadOnlyList<Source>> ListAsync(CancellationToken ct);
    Task<Source?> GetAsync(long id, CancellationToken ct);

    /// <summary>Renames a playlist or points it at a different origin.</summary>
    Task UpdateSourceAsync(
        long id,
        string name,
        string? url,
        string? importOrigin,
        CancellationToken ct = default);

    Task SaveEpgConfigAsync(
        long id,
        bool enabled,
        int refreshHours,
        bool useLogos,
        CancellationToken ct = default);

    Task SetEpgStatusAsync(long id, EpgSyncStatus status, CancellationToken ct = default);

    Task RecordEpgSyncAsync(
        long id,
        EpgSyncStatus status,
        int channels,
        int programmes,
        DateTimeOffset? syncedAt,
        CancellationToken ct = default);

    Task UpdateEpgLogosAsync(
        long id,
        IReadOnlyDictionary<string, string> logosByChannelKey,
        CancellationToken ct = default);
}
