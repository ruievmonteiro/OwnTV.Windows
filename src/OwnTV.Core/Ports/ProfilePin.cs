using System.Security.Cryptography;

namespace OwnTV.Core.Ports;

/// <summary>Salted PIN hashes stored on profiles; legacy plain values still verify.</summary>
public static class ProfilePin
{
    private const int Iterations = 100_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    public static string Hash(string pin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pin);

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            pin, salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"{Iterations}${Convert.ToHexStringLower(salt)}${Convert.ToHexStringLower(hash)}";
    }

    public static bool Verify(string pin, string? stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return false;
        }

        var parts = stored.Split('$');
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], out var iterations) || iterations <= 0)
        {
            return string.Equals(pin, stored, StringComparison.Ordinal);
        }

        try
        {
            var salt = Convert.FromHexString(parts[1]);
            var expected = Convert.FromHexString(parts[2]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(
                pin, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return string.Equals(pin, stored, StringComparison.Ordinal);
        }
    }
}
