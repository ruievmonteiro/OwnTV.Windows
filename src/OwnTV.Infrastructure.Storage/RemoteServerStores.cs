using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Non-sensitive remote-server config in <c>windows_meta</c> (the existing Windows-only KV
/// table — no schema change), one JSON row per source under
/// <c>remote_server.{profileId}.{id}</c>. Secrets never reach this store.
/// </summary>
public sealed class MobileRemoteServerConfigStore(MobileDatabase database) : IRemoteServerConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private const string KeyPrefix = "remote_server.";

    public async Task<IReadOnlyList<RemoteServerConfig>> ListAsync(long profileId, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT `value` FROM windows_meta WHERE `key` LIKE $prefix ORDER BY `key`;
            """).Bind("$prefix", $"{KeyPrefix}{profileId}.%");
        var result = new List<RemoteServerConfig>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var config = Deserialize(reader.GetString(0));
            if (config.ProfileId == profileId)
            {
                result.Add(config);
            }
        }

        return result;
    }

    public async Task<RemoteServerConfig?> GetAsync(long profileId, string id, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT `value` FROM windows_meta WHERE `key` = $key;
            """).Bind("$key", KeyFor(profileId, id));
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return value is null ? null : Deserialize(value);
    }

    public async Task SaveAsync(RemoteServerConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
            ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
            """)
            .Bind("$key", KeyFor(config.ProfileId, config.Id))
            .Bind("$value", JsonSerializer.Serialize(config, JsonOptions));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(long profileId, string id, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            DELETE FROM windows_meta WHERE `key` = $key;
            """).Bind("$key", KeyFor(profileId, id));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string KeyFor(long profileId, string id) => $"{KeyPrefix}{profileId}.{id}";

    private static RemoteServerConfig Deserialize(string json) =>
        JsonSerializer.Deserialize<RemoteServerConfig>(json, JsonOptions)
        ?? throw new IOException("Invalid stored remote-server config.");
}

/// <summary>
/// Secrets in the Windows Credential Manager (generic credentials, per-machine persistence)
/// via advapi32. The secret exists only for the duration of each call: it is never stored by
/// this class, never logged, and error messages carry only the Win32 code. Tests always use a
/// fake <see cref="ICredentialStore"/> — this implementation is never exercised against the
/// real vault in tests.
/// </summary>
public sealed class WinCredCredentialStore : ICredentialStore
{
    private const int TypeGeneric = 1;
    private const int PersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    public Task SetAsync(string target, string? userName, string secret, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentNullException.ThrowIfNull(secret);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows Credential Manager requires Windows.");
        }

        var blob = Encoding.Unicode.GetBytes(secret);
        var blobPtr = blob.Length == 0 ? IntPtr.Zero : Marshal.AllocHGlobal(blob.Length);
        try
        {
            if (blob.Length > 0)
            {
                Marshal.Copy(blob, 0, blobPtr, blob.Length);
            }

            var credential = new Credential
            {
                Type = TypeGeneric,
                TargetName = target,
                CredentialBlobSize = blob.Length,
                CredentialBlob = blobPtr,
                Persist = PersistLocalMachine,
                UserName = userName ?? string.Empty,
            };
            if (!CredWriteW(ref credential, 0))
            {
                throw Failure("write");
            }
        }
        finally
        {
            if (blobPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(blobPtr);
            }
        }

        return Task.CompletedTask;
    }

    public Task<string?> GetAsync(string target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows Credential Manager requires Windows.");
        }

        if (!CredReadW(target, TypeGeneric, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
            {
                return Task.FromResult<string?>(null);
            }

            throw Failure("read", error);
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.CredentialBlobSize <= 0 || credential.CredentialBlob == IntPtr.Zero)
            {
                return Task.FromResult<string?>(string.Empty);
            }

            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            return Task.FromResult<string?>(Encoding.Unicode.GetString(bytes));
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public Task DeleteAsync(string target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows Credential Manager requires Windows.");
        }

        if (!CredDeleteW(target, TypeGeneric, 0))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != ErrorNotFound)
            {
                throw Failure("delete", error);
            }
        }

        return Task.CompletedTask;
    }

    private static CredentialStoreException Failure(string operation) =>
        Failure(operation, Marshal.GetLastWin32Error());

    private static CredentialStoreException Failure(string operation, int error) =>
        new($"Credential store {operation} failed (win32 {error}).");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public string? TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(ref Credential credential, int flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string targetName, int type, int flags, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string targetName, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr credentialPtr);
}
