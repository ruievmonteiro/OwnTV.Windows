namespace OwnTV.Backup.Own;

/// <summary>
/// Validates asset names stored inside a .own container. Names are forward-slash relative
/// paths; traversal, absolute paths and drive prefixes are rejected before any disk write.
/// </summary>
public static class AssetPaths
{
    private static readonly string[] Prefixes =
    [
        FormatConstants.BackupEntry,
        FormatConstants.WallpaperPrefix,
        FormatConstants.SubtitlesPrefix,
        FormatConstants.AvatarsPrefix
    ];

    public static bool IsValid(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 260 || name.Contains('\\') || name.Contains(':'))
        {
            return false;
        }

        if (name.StartsWith('/') || name.Split('/').Any(part => part is ".." or "." or ""))
        {
            return false;
        }

        return Prefixes.Any(prefix =>
            name.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    public static void Validate(string? name)
    {
        if (!IsValid(name))
        {
            throw new InvalidDataException($"Invalid asset path: '{name}'.");
        }
    }
}
