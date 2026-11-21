namespace OwnTV.Sync.Local;

/// <summary>
/// Wire contract shared by the desktop client and the peer endpoint.
/// Requests are signed over <c>METHOD|path?query|time|nonce|sha256(body)</c>.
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

    public const int DefaultPort = 8710;
    public const int MaxBodyBytes = 128 * 1024 * 1024;
    public const int MaxHeaderBytes = 16 * 1024;
}
