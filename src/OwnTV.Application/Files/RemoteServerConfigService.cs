using OwnTV.Core.Files;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Files;

/// <summary>
/// User-configured SMB/WebDAV/Jellyfin servers, persisted per profile (15.1 split): the
/// non-sensitive config in <see cref="IRemoteServerConfigStore"/> (windows_meta), the secret
/// only in <see cref="ICredentialStore"/> (Windows Credential Manager), fetched at operation
/// time and never logged or written to SQLite. Writes go credential-first so a vault failure
/// leaves neither a half-saved config nor a plaintext fallback; removal deletes the credential
/// first for the same reason. Every operation is scoped to the profile it was given — a switch
/// exposes only that profile's sources, and targets are namespaced per profile+source.
/// </summary>
public sealed class RemoteServerConfigService(
    IRemoteServerConfigStore configs,
    ICredentialStore credentials)
{
    private readonly IRemoteServerConfigStore _configs =
        configs ?? throw new ArgumentNullException(nameof(configs));
    private readonly ICredentialStore _credentials =
        credentials ?? throw new ArgumentNullException(nameof(credentials));

    // ---- create ----------------------------------------------------------------------------

    public async Task<RemoteServerConfig> CreateSmbAsync(
        long profileId, SmbSource source, SmbCredentials? credentials = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var config = new RemoteServerConfig(
            NewId(), profileId, RemoteServerKind.Smb,
            Host: source.Host, Share: source.Share, BaseSegments: source.BaseSegments.ToList(),
            Username: source.Username, Encrypted: source.Encrypted);
        await StoreSecretIfAnyAsync(config,
            credentials?.Password is { } password ? (credentials.Username ?? source.Username, password) : null, ct)
            .ConfigureAwait(false);
        await _configs.SaveAsync(config, ct).ConfigureAwait(false);
        return config;
    }

    public async Task<RemoteServerConfig> CreateWebDavAsync(
        long profileId, WebDavSource source, WebDavCredentials? credentials = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var config = new RemoteServerConfig(
            NewId(), profileId, RemoteServerKind.WebDav,
            BaseUrl: source.BaseUrl.AbsoluteUri.TrimEnd('/'), Username: source.Username);
        await StoreSecretIfAnyAsync(config,
            credentials?.Password is { } password ? (credentials.Username ?? source.Username, password) : null, ct)
            .ConfigureAwait(false);
        await _configs.SaveAsync(config, ct).ConfigureAwait(false);
        return config;
    }

    public async Task<RemoteServerConfig> CreateJellyfinAsync(
        long profileId, string serverUrl, string userId, string? username, string? deviceId,
        string? accessToken, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        _ = WebDavSource.Parse(serverUrl); // same absolute-http(s), no-userinfo rule as WebDAV roots
        var config = new RemoteServerConfig(
            NewId(), profileId, RemoteServerKind.Jellyfin,
            ServerUrl: serverUrl.Trim().TrimEnd('/'), Username: username, UserId: userId, DeviceId: deviceId);
        await StoreSecretIfAnyAsync(config,
            accessToken is not null ? (username, accessToken) : null, ct).ConfigureAwait(false);
        await _configs.SaveAsync(config, ct).ConfigureAwait(false);
        return config;
    }

    // ---- edit (credential rotation only when a new secret is supplied) -----------------------

    public async Task<RemoteServerConfig> EditSmbAsync(
        long profileId, string id, SmbSource source, SmbCredentials? credentials = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var existing = await RequireAsync(profileId, id, RemoteServerKind.Smb, ct).ConfigureAwait(false);
        var updated = existing with
        {
            Host = source.Host,
            Share = source.Share,
            BaseSegments = source.BaseSegments.ToList(),
            Username = source.Username,
            Encrypted = source.Encrypted,
        };
        await StoreSecretIfAnyAsync(updated,
            credentials?.Password is { } password ? (credentials.Username ?? source.Username, password) : null, ct)
            .ConfigureAwait(false);
        await _configs.SaveAsync(updated, ct).ConfigureAwait(false);
        return updated;
    }

    public async Task<RemoteServerConfig> EditWebDavAsync(
        long profileId, string id, WebDavSource source, WebDavCredentials? credentials = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var existing = await RequireAsync(profileId, id, RemoteServerKind.WebDav, ct).ConfigureAwait(false);
        var updated = existing with
        {
            BaseUrl = source.BaseUrl.AbsoluteUri.TrimEnd('/'),
            Username = source.Username,
        };
        await StoreSecretIfAnyAsync(updated,
            credentials?.Password is { } password ? (credentials.Username ?? source.Username, password) : null, ct)
            .ConfigureAwait(false);
        await _configs.SaveAsync(updated, ct).ConfigureAwait(false);
        return updated;
    }

    public async Task<RemoteServerConfig> EditJellyfinAsync(
        long profileId, string id, string serverUrl, string userId, string? username, string? deviceId,
        string? accessToken = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        _ = WebDavSource.Parse(serverUrl);
        var existing = await RequireAsync(profileId, id, RemoteServerKind.Jellyfin, ct).ConfigureAwait(false);
        var updated = existing with
        {
            ServerUrl = serverUrl.Trim().TrimEnd('/'),
            UserId = userId,
            Username = username,
            DeviceId = deviceId,
        };
        await StoreSecretIfAnyAsync(updated,
            accessToken is not null ? (username, accessToken) : null, ct).ConfigureAwait(false);
        await _configs.SaveAsync(updated, ct).ConfigureAwait(false);
        return updated;
    }

    // ---- list / get ---------------------------------------------------------------------------

    public Task<IReadOnlyList<RemoteServerConfig>> ListAsync(
        long profileId, RemoteServerKind? kind = null, CancellationToken ct = default) =>
        kind is null
            ? _configs.ListAsync(profileId, ct)
            : FilterByKindAsync(profileId, kind.Value, ct);

    private async Task<IReadOnlyList<RemoteServerConfig>> FilterByKindAsync(
        long profileId, RemoteServerKind kind, CancellationToken ct) =>
        (await _configs.ListAsync(profileId, ct).ConfigureAwait(false))
            .Where(config => config.Kind == kind)
            .ToList();

    public Task<RemoteServerConfig?> GetAsync(long profileId, string id, CancellationToken ct = default) =>
        _configs.GetAsync(profileId, id, ct);

    // ---- remove --------------------------------------------------------------------------------

    /// <summary>
    /// Removes the source and its credential. The credential goes first: if the vault refuses,
    /// the config stays (retryable) instead of orphaning a secret nobody can reach.
    /// </summary>
    public async Task RemoveAsync(long profileId, string id, CancellationToken ct = default)
    {
        var existing = await RequireAsync(profileId, id, ct).ConfigureAwait(false);
        await _credentials.DeleteAsync(existing.CredentialTarget, ct).ConfigureAwait(false);
        await _configs.DeleteAsync(profileId, id, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes only the stored secret; the (non-sensitive) config stays listed.</summary>
    public async Task RemoveCredentialsAsync(long profileId, string id, CancellationToken ct = default)
    {
        var existing = await RequireAsync(profileId, id, ct).ConfigureAwait(false);
        await _credentials.DeleteAsync(existing.CredentialTarget, ct).ConfigureAwait(false);
    }

    // ---- resolve at use --------------------------------------------------------------------------

    public async Task<SmbCredentials> ResolveSmbCredentialsAsync(
        long profileId, string id, CancellationToken ct = default)
    {
        var config = await RequireAsync(profileId, id, RemoteServerKind.Smb, ct).ConfigureAwait(false);
        var secret = await RequireSecretAsync(config, ct).ConfigureAwait(false);
        return new SmbCredentials(config.Username, secret);
    }

    public async Task<WebDavCredentials> ResolveWebDavCredentialsAsync(
        long profileId, string id, CancellationToken ct = default)
    {
        var config = await RequireAsync(profileId, id, RemoteServerKind.WebDav, ct).ConfigureAwait(false);
        var secret = await RequireSecretAsync(config, ct).ConfigureAwait(false);
        return new WebDavCredentials(config.Username, secret);
    }

    /// <summary>Rebuilds the in-memory Jellyfin session (user id + device id from config, token from the vault).</summary>
    public async Task<JellyfinSession> ResolveJellyfinSessionAsync(
        long profileId, string id, CancellationToken ct = default)
    {
        var config = await RequireAsync(profileId, id, RemoteServerKind.Jellyfin, ct).ConfigureAwait(false);
        var secret = await RequireSecretAsync(config, ct).ConfigureAwait(false);
        return new JellyfinSession(
            config.UserId ?? throw new InvalidOperationException("Jellyfin config is missing its user id."),
            secret,
            config.DeviceId);
    }

    // ---- internals --------------------------------------------------------------------------------

    private async Task StoreSecretIfAnyAsync(
        RemoteServerConfig config, (string? UserName, string Secret)? secret, CancellationToken ct)
    {
        if (secret is { } value)
        {
            await _credentials.SetAsync(config.CredentialTarget, value.UserName, value.Secret, ct)
                .ConfigureAwait(false);
        }
    }

    private async Task<string> RequireSecretAsync(RemoteServerConfig config, CancellationToken ct)
    {
        var secret = await _credentials.GetAsync(config.CredentialTarget, ct).ConfigureAwait(false);
        return secret ?? throw new CredentialMissingException(config.Kind, config.ProfileId, config.Id);
    }

    private async Task<RemoteServerConfig> RequireAsync(long profileId, string id, CancellationToken ct) =>
        await _configs.GetAsync(profileId, id, ct).ConfigureAwait(false)
        ?? throw new KeyNotFoundException($"Remote server {id} does not exist in profile {profileId}.");

    private async Task<RemoteServerConfig> RequireAsync(
        long profileId, string id, RemoteServerKind kind, CancellationToken ct)
    {
        var config = await RequireAsync(profileId, id, ct).ConfigureAwait(false);
        if (config.Kind != kind)
        {
            throw new InvalidOperationException($"Remote server {id} is a {config.Kind} source, not {kind}.");
        }

        return config;
    }

    private static string NewId() => Guid.NewGuid().ToString("N");
}
