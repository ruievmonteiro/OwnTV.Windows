using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local;

/// <summary>HMAC-SHA256 request signing with a five-minute clock window.</summary>
public sealed class HmacRequestSigner(TimeProvider? timeProvider = null) : IRequestSigner
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public string Sign(
        string secret,
        string method,
        string path,
        long timeUnixMs,
        string nonce,
        ReadOnlySpan<byte> body)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        ArgumentException.ThrowIfNullOrEmpty(nonce);

        var bodyHash = Convert.ToHexStringLower(SHA256.HashData(body));
        var payload = string.Join(
            '|',
            method.ToUpperInvariant(),
            path,
            timeUnixMs.ToString(CultureInfo.InvariantCulture),
            nonce,
            bodyHash);

        var key = Encoding.UTF8.GetBytes(secret);
        var signature = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(signature);
    }

    /// <summary>Signs the OwnTV_Core canonical form: the query string is not part of the payload.</summary>
    public string SignCore(
        string secret,
        string method,
        string path,
        long timeUnixMs,
        string nonce,
        ReadOnlySpan<byte> body)
    {
        var query = path.IndexOf('?');
        return Sign(secret, method, query >= 0 ? path[..query] : path, timeUnixMs, nonce, body);
    }

    public string NewNonce() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

    /// <summary>The 32-character hex nonce used by OwnTV_Core.</summary>
    public string NewCoreNonce() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public bool IsWithinWindow(long timeUnixMs, long nowUnixMs)
    {
        var window = (long)Window.TotalMilliseconds;
        return timeUnixMs >= nowUnixMs - window && timeUnixMs <= nowUnixMs + window;
    }

    public long NowUnixMs => _time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Constant-time comparison of two hex signatures.</summary>
    public static bool FixedTimeEquals(string expected, string actual)
    {
        if (expected.Length != actual.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(actual));
    }
}
