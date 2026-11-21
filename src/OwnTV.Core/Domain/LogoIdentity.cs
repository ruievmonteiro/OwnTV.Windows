using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace OwnTV.Core.Domain;

/// <summary>Pure helpers for logo cache keys and monogram fallbacks.</summary>
public static class LogoIdentity
{
    public static string CacheKey(string url)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        return Convert.ToHexStringLower(hash.AsSpan(0, 12));
    }

    public static uint Hash(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return BinaryPrimitives.ReadUInt32LittleEndian(hash);
    }

    public static string Initials(string? name)
    {
        var words = (name ?? string.Empty).Split(
            ' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (words.Length == 0)
        {
            return "?";
        }

        if (words.Length == 1)
        {
            return words[0].Length == 1
                ? words[0].ToUpperInvariant()
                : string.Concat(words[0][0], words[0][1]).ToUpperInvariant();
        }

        return string.Concat(words[0][0], words[1][0]).ToUpperInvariant();
    }
}
