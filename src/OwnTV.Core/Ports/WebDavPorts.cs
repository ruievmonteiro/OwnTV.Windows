using OwnTV.Core.Files;

namespace OwnTV.Core.Ports;

/// <summary>
/// PROPFIND access to one WebDAV server. The implementation never follows redirects (Core's
/// client is built with redirects off) and only ever sends credentials to the configured
/// source's own host.
/// </summary>
public interface IWebDavFileSystem
{
    /// <summary>
    /// Lists the entries directly inside <paramref name="segments"/> (PROPFIND Depth: 1),
    /// classified like device files. Entries carry absolute server URLs as locations.
    /// </summary>
    Task<FileListing> ListFolderAsync(
        WebDavSource source, IReadOnlyList<string> segments, WebDavCredentials? credentials, CancellationToken ct);

    /// <summary>
    /// The size of the file at <paramref name="fileUrl"/> on the source's own host (PROPFIND
    /// Depth: 0), or null when the server answers 404 for it.
    /// </summary>
    Task<long?> GetFileSizeAsync(
        WebDavSource source, string fileUrl, WebDavCredentials? credentials, CancellationToken ct);
}
