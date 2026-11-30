using OwnTV.Core.Ports;

namespace OwnTV.Sync.Local;

/// <summary>
/// Wire contracts for Local Sync. The legacy Windows v1 contract signs
/// <c>METHOD|path?query|time|nonce|sha256(body)</c>; the canonical OwnTV_Core contract signs
/// <c>METHOD|path|time|nonce|sha256(body)</c> and is the interoperability target.
/// </summary>
public static class SyncProtocol
{
    public const int Version = 1;
    public const string Prefix = "/owntv/v1";
    public const string HelloPath = Prefix + "/hello";
    public const string PairPath = Prefix + "/pair";
    public const string NegotiatePath = Prefix + "/sync/negotiate";
    public const string ExportPath = Prefix + "/sync/export";
    public const string ImportPath = Prefix + "/sync/import";
    public const string DisablePath = Prefix + "/sync/disable";

    public const string DeviceHeader = "X-OwnTV-Device";
    public const string TimeHeader = "X-OwnTV-Time";
    public const string NonceHeader = "X-OwnTV-Nonce";
    public const string SignatureHeader = "X-OwnTV-Signature";
    public const string SchemaHeader = "X-OwnTV-Schema";
    public const string CredentialHeader = "X-Companion-Pin";

    public const int DefaultPort = 8710;

    /// <summary>Core routes, verbatim from OwnTV_Core 1.0.72 (the version pinned by OwnTV_Mobile).</summary>
    public const int CorePayloadVersion = 21;
    public const int CoreManualPort = 8089;
    public const int CoreAutoSyncPort = 8090;
    public const string CoreHelloPath = "/sync/hello";
    public const string CorePairPath = "/sync/pair";
    public const string CoreAutoSyncAskPath = "/sync/auto-sync";
    public const string CoreAutoHelloPath = "/sync/auto/hello";
    public const string CoreAutoExportPath = "/sync/auto/export";
    public const string CoreAutoImportPath = "/sync/auto/import";
    public const string CoreAutoNoticePath = "/sync/auto/notice";
    public const string CoreBackupDownloadPath = "/backup.own";
    public const string CoreBackupUploadPath = "/backup";

    public const string CoreDeviceHeader = "x-owntv-device";
    public const string CoreTimeHeader = "x-owntv-time";
    public const string CoreNonceHeader = "x-owntv-nonce";
    public const string CoreSignatureHeader = "x-owntv-signature";

    public const string ServiceType = "_owntv._tcp.";
    public const string AutoServiceType = "_owntv-auto._tcp.";
    public const string ServiceIdAttribute = "id";

    /// <summary>Core caps a backup/sync body at 16 MiB and a form post at 64 KiB.</summary>
    public const int MaxBodyBytes = 16 * 1024 * 1024;
    public const int MaxFormBodyBytes = 64 * 1024;
    public const int MaxHeaderBytes = 16 * 1024;

    /// <summary>
    /// Parses a section name from either generation. Core uses SCREAMING_SNAKE_CASE with different
    /// names for Playlists and ManualReorder, so a raw Enum.TryParse silently drops them.
    /// </summary>
    public static bool TryParseSection(string? name, out BackupSection section)
    {
        switch (name?.Trim().ToUpperInvariant())
        {
            case "SOURCES":
            case "PLAYLISTS":
                section = BackupSection.Playlists;
                return true;
            case "MANUAL_REORDER":
            case "MANUALREORDER":
                section = BackupSection.ManualReorder;
                return true;
            default:
                return Enum.TryParse(name, ignoreCase: true, out section);
        }
    }

    /// <summary>The name OwnTV_Core writes on the wire for a Windows BackupSection.</summary>
    public static string ToCoreSectionName(BackupSection section) => section switch
    {
        BackupSection.Playlists => "SOURCES",
        BackupSection.ManualReorder => "MANUAL_REORDER",
        _ => section.ToString().ToUpperInvariant()
    };
}
