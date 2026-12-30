using System.Net.Sockets;
using System.Runtime.InteropServices;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// SMB access through UNC paths (<c>\\host\share\...</c>) with the Windows SMB client — the
/// platform equivalent of Core's smbj transport (<c>SmbStorage</c>), so no SMB library is
/// needed and mpv opens the same UNC paths natively. Like Core's <c>reach</c>, a TCP probe of
/// port 445 bounds the wait for a host that is off (the OS SMB connect would otherwise take
/// minutes); every call honours the caller's cancellation token.
/// </summary>
public sealed class UncFileSystem : ISmbFileSystem
{
    /// <summary>Core <c>REACH_SECONDS</c>: how long a silent host may hold up discovery.</summary>
    private const int ReachSeconds = 5;

    public Task<FileListing> ListFolderAsync(string uncPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uncPath);
        return Task.Run(async () =>
        {
            await ReachAsync(uncPath, ct).ConfigureAwait(false);
            var entries = new List<LocalFile>();
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(uncPath))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(entryPath);
                // Core's SmbFolder.entries skips invalid names and reparse points.
                if (!SmbSource.IsValidSegment(name))
                {
                    continue;
                }

                var attributes = File.GetAttributes(entryPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                var kind = FileListing.Classify(name, isDirectory);
                if (kind is null)
                {
                    continue;
                }

                long? sizeBytes = isDirectory ? null : new FileInfo(entryPath).Length;
                var modifiedMs = new DateTimeOffset(File.GetLastWriteTimeUtc(entryPath)).ToUnixTimeMilliseconds();
                entries.Add(new LocalFile(entryPath, name, kind.Value, sizeBytes, modifiedMs > 0 ? modifiedMs : null));
            }

            return new FileListing(entries);
        }, ct);
    }

    public Task<long?> GetFileSizeAsync(string uncPath, CancellationToken ct) =>
        Task.Run<long?>(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(uncPath))
            {
                return null;
            }

            var info = new FileInfo(uncPath);
            return info.Exists ? info.Length : null;
        }, ct);

    /// <summary>
    /// Probes host:445 for UNC paths only (local paths are already known reachable). Mirrors
    /// Core's <c>SmbStorage.reach</c>: failure surfaces as a plain unreachable-server error.
    /// </summary>
    private static async Task ReachAsync(string uncPath, CancellationToken ct)
    {
        if (!uncPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return;
        }

        var host = uncPath.TrimStart('\\').Split('\\')[0];
        if (string.IsNullOrWhiteSpace(host))
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(ReachSeconds));
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, 445, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("The SMB server could not be reached.");
        }
        catch (SocketException)
        {
            throw new IOException("The SMB server could not be reached.");
        }
    }
}

/// <summary>
/// Establishes the process's SMB session for a share with <c>WNetAddConnection2</c> — credentials
/// exist only for that call: they are never stored, persisted or logged (Core seals its passwords
/// in the Android Keystore; there is no equivalent vault in this codebase, so in-memory only).
/// Without credentials the current Windows sign-in is used and this does nothing.
/// </summary>
public sealed class WNetSmbSessionProvider : ISmbSessionProvider
{
    private const int ErrorLogonFailure = 1326;
    private const int ErrorInvalidPassword = 86;
    private const int ErrorSessionCredentialConflict = 1219;

    public Task EnsureSessionAsync(SmbSource source, SmbCredentials? credentials, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(credentials?.Username))
        {
            return Task.CompletedTask;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Credentialed SMB sessions require Windows.");
        }

        var remoteName = source.RootUncPath;
        var result = AddConnection(remoteName, credentials);
        if (result == ErrorSessionCredentialConflict)
        {
            // Another sign-in owns this share in the OS session: drop it and retry once with ours.
            _ = WNetCancelConnection2W(remoteName, 0, true);
            result = AddConnection(remoteName, credentials);
        }

        if (result == 0)
        {
            return Task.CompletedTask;
        }

        if (result is ErrorLogonFailure or ErrorInvalidPassword or ErrorSessionCredentialConflict)
        {
            throw new SmbAuthenticationException(source.Host, source.Share);
        }

        throw new IOException($"SMB connection failed (win32 {result}).");
    }

    private static int AddConnection(string remoteName, SmbCredentials credentials)
    {
        var resource = new NetResource
        {
            Scope = 2, // RESOURCE_GLOBALNET
            Type = 1,  // RESOURCETYPE_DISK
            DisplayType = 0,
            Usage = 0,
            LocalName = null,
            RemoteName = remoteName,
            Provider = null,
        };
        return WNetAddConnection2W(ref resource, credentials.Password ?? string.Empty, credentials.Username, 0);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope;
        public int Type;
        public int DisplayType;
        public int Usage;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? LocalName;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? RemoteName;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Provider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2W(ref NetResource netResource, string password, string? username, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2W(string name, int flags, bool force);
}
