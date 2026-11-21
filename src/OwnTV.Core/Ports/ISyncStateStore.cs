namespace OwnTV.Core.Ports;

public sealed record PairedDevice(
    string DeviceId,
    string Name,
    string Secret,
    string Address,
    int Port,
    DateTimeOffset PairedAtUtc);

public sealed record AutoSyncAgreement(
    string DeviceId,
    IReadOnlySet<string> Sections,
    long LocalProfileId,
    string TheirProfileName,
    long GapMs,
    long LastAttemptAtUtcMs,
    long LastSuccessAtUtcMs,
    int Failures);

/// <summary>
/// Persistence port owned by Core and implemented by Infrastructure.Storage.
/// Keeps Sync.Local independent from any database technology.
/// </summary>
public interface ISyncStateStore
{
    Task<PairedDevice?> GetPairedAsync(string deviceId, CancellationToken ct);
    Task<IReadOnlyList<PairedDevice>> ListPairedAsync(CancellationToken ct);
    Task UpsertPairedAsync(PairedDevice device, CancellationToken ct);
    Task RemovePairedAsync(string deviceId, CancellationToken ct);

    Task<AutoSyncAgreement?> GetAgreementAsync(string deviceId, CancellationToken ct);
    Task<IReadOnlyList<AutoSyncAgreement>> ListDueAgreementsAsync(long nowUtcMs, CancellationToken ct);
    Task UpsertAgreementAsync(AutoSyncAgreement agreement, CancellationToken ct);
    Task RemoveAgreementAsync(string deviceId, CancellationToken ct);

    /// <summary>Returns false when the nonce was already seen inside the replay window.</summary>
    Task<bool> TryRememberNonceAsync(string nonce, long receivedAtUtcMs, CancellationToken ct);
}
