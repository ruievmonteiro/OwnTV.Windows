using OwnTV.Core.Files;

namespace OwnTV.Core.Ports;

/// <summary>
/// The two filesystem operations the SMB Files slice needs. The Windows implementation reaches
/// shares through their UNC paths with the OS SMB client (the platform equivalent of Core's
/// smbj transport); tests substitute a temp-directory-backed fake.
/// </summary>
public interface ISmbFileSystem
{
    /// <summary>
    /// Lists one folder (Core <c>SmbFolder.entries</c>): recognised media and folders only,
    /// invalid names and reparse points skipped. Entries carry UNC locations.
    /// </summary>
    Task<FileListing> ListFolderAsync(string uncPath, CancellationToken ct);

    /// <summary>The size of a file, or null when it does not exist or is not a regular file.</summary>
    Task<long?> GetFileSizeAsync(string uncPath, CancellationToken ct);
}

/// <summary>
/// Establishes the OS-level SMB session for a share before it is touched. With no credentials
/// the current Windows sign-in is used and this is a no-op.
/// </summary>
public interface ISmbSessionProvider
{
    /// <summary>
    /// Ensures a session exists for <paramref name="source"/>'s share. Throws
    /// <see cref="SmbAuthenticationException"/> when the share refuses
    /// <paramref name="credentials"/>; the credentials themselves are never retained.
    /// </summary>
    Task EnsureSessionAsync(SmbSource source, SmbCredentials? credentials, CancellationToken ct);
}
