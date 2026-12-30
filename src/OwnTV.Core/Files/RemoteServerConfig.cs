namespace OwnTV.Core.Files;

/// <summary>Kinds of user-configured file/movie servers (15.1 secure persistence).</summary>
public enum RemoteServerKind
{
    Smb,
    WebDav,
    Jellyfin,
}

/// <summary>
/// Non-sensitive configuration of one user-configured server, persisted per profile.
/// Deliberately carries **no secret**: SMB/WebDAV passwords and the Jellyfin access token
/// live only in the Windows credential store (see <see cref="CredentialTarget"/>), never in
/// SQLite — unlike the pre-existing plaintext <c>sources.password</c> pattern for Xtream.
/// Kind-specific fields are null for the other kinds (Smb: Host/Share/BaseSegments/Encrypted;
/// WebDav: BaseUrl; Jellyfin: ServerUrl/UserId/DeviceId).
/// </summary>
public sealed record RemoteServerConfig(
    string Id,
    long ProfileId,
    RemoteServerKind Kind,
    string? Host = null,
    string? Share = null,
    IReadOnlyList<string>? BaseSegments = null,
    string? BaseUrl = null,
    string? ServerUrl = null,
    string? Username = null,
    string? UserId = null,
    string? DeviceId = null,
    bool Encrypted = false)
{
    /// <summary>The credential-vault target for this source's secret (namespaced per profile+source).</summary>
    public string CredentialTarget => CredentialTargetFor(Kind, ProfileId, Id);

    /// <summary>
    /// The one credential target naming scheme: profiles can never collide or leak into each
    /// other because the profile id is part of every target.
    /// </summary>
    public static string CredentialTargetFor(RemoteServerKind kind, long profileId, string id) =>
        $"OwnTV/Files/{kind.ToString().ToLowerInvariant()}/{profileId}/{id}";

    /// <summary>Rebuilds the transport source for an SMB config.</summary>
    public SmbSource ToSmbSource() =>
        Kind == RemoteServerKind.Smb
            ? new SmbSource(Host ?? throw new InvalidOperationException("SMB config is missing its host."),
                Share ?? throw new InvalidOperationException("SMB config is missing its share."),
                BaseSegments ?? [], Username, Encrypted)
            : throw new InvalidOperationException("This config is not an SMB source.");

    /// <summary>Rebuilds the transport source for a WebDAV config.</summary>
    public WebDavSource ToWebDavSource() =>
        Kind == RemoteServerKind.WebDav
            ? WebDavSource.Parse(BaseUrl ?? throw new InvalidOperationException("WebDAV config is missing its base URL."), Username)
            : throw new InvalidOperationException("This config is not a WebDAV source.");
}

/// <summary>
/// The credential vault refused an operation. The message carries only the Win32 code —
/// never the target's secret or the username that was tried.
/// </summary>
public sealed class CredentialStoreException(string message) : IOException(message);

/// <summary>
/// No credential is stored for a configured source (never saved, or removed). Secret-free:
/// names only the kind/profile/source id.
/// </summary>
public sealed class CredentialMissingException(RemoteServerKind kind, long profileId, string sourceId)
    : IOException($"No stored credential for {kind} source {sourceId} in profile {profileId}.")
{
    public RemoteServerKind Kind { get; } = kind;
    public long ProfileId { get; } = profileId;
    public string SourceId { get; } = sourceId;
}
