using OwnTV.Core.Files;

namespace OwnTV.Core.Ports;

/// <summary>
/// Secret storage (Windows Credential Manager in production; a fake in tests). Secrets are
/// addressed by namespaced targets (see <see cref="RemoteServerConfig.CredentialTargetFor"/>)
/// and must never be written to SQLite or logged by implementations.
/// </summary>
public interface ICredentialStore
{
    /// <summary>Stores (or replaces) one secret. Throws <see cref="CredentialStoreException"/> on failure.</summary>
    Task SetAsync(string target, string? userName, string secret, CancellationToken ct);

    /// <summary>Reads one secret, or null when none is stored for the target.</summary>
    Task<string?> GetAsync(string target, CancellationToken ct);

    /// <summary>Deletes one secret; deleting a missing target is not an error.</summary>
    Task DeleteAsync(string target, CancellationToken ct);
}

/// <summary>
/// Non-sensitive remote-server configuration, persisted per profile (windows_meta in the
/// mobile-parity database). Implementations must never see — let alone store — a secret.
/// </summary>
public interface IRemoteServerConfigStore
{
    /// <summary>Every config of one profile, oldest first.</summary>
    Task<IReadOnlyList<RemoteServerConfig>> ListAsync(long profileId, CancellationToken ct);

    /// <summary>One config of one profile by id, or null.</summary>
    Task<RemoteServerConfig?> GetAsync(long profileId, string id, CancellationToken ct);

    /// <summary>Inserts or replaces one config (its ProfileId scopes the row).</summary>
    Task SaveAsync(RemoteServerConfig config, CancellationToken ct);

    /// <summary>Deletes one config of one profile; missing ids are not an error.</summary>
    Task DeleteAsync(long profileId, string id, CancellationToken ct);
}
