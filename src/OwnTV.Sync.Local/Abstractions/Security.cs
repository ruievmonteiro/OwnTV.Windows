namespace OwnTV.Sync.Local.Abstractions;

/// <summary>
/// HMAC-SHA256 over method|path|time|nonce|sha256(body).
/// The shared secret is never written to the wire or to logs.
/// </summary>
public interface IRequestSigner
{
    string Sign(string secret, string method, string path, long timeUnixMs, string nonce, ReadOnlySpan<byte> body);

    /// <summary>OwnTV_Core form: the query string is excluded from the canonical message.</summary>
    string SignCore(string secret, string method, string path, long timeUnixMs, string nonce, ReadOnlySpan<byte> body);

    string NewNonce();
    string NewCoreNonce();
    bool IsWithinWindow(long timeUnixMs, long nowUnixMs);
}
