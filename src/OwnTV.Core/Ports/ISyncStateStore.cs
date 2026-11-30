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
    int Failures)
{
    private const long BackoffStepMs = 15 * 60_000L;
    private const long BackoffCapMs = 24 * 60 * 60_000L;

    /// <summary>
    /// Core's due rule: the timing gap after the last success, plus an exponential backoff after
    /// failures. Never earlier than the gap, never more than a day of backoff.
    /// </summary>
    public bool IsDue(long nowUtcMs)
    {
        var afterSuccess = LastSuccessAtUtcMs == 0 ? 0L : LastSuccessAtUtcMs + GapMs;
        if (Failures <= 0)
        {
            return afterSuccess <= nowUtcMs;
        }

        return Math.Max(afterSuccess, LastAttemptAtUtcMs + BackoffMs()) <= nowUtcMs;
    }

    public long BackoffMs()
    {
        if (Failures <= 0)
        {
            return 0;
        }

        var doubled = BackoffStepMs << Math.Clamp(Failures - 1, 0, 10);
        var ceiling = GapMs > 0 ? Math.Min(GapMs, BackoffCapMs) : BackoffCapMs;
        return Math.Min(Math.Max(doubled, BackoffStepMs), ceiling);
    }
}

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
