namespace OwnTV.Core.Updates;

/// <summary>
/// Parses tag names such as <c>v1.2.3</c> or <c>1.2.3-beta.1</c> into comparable versions.
/// Pure logic: no I/O and no dependency on the running assembly.
/// </summary>
public static class UpdateVersion
{
    public static bool TryParse(string? text, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        if (value.StartsWith('v') || value.StartsWith('V'))
        {
            value = value[1..];
        }

        var suffix = value.IndexOfAny(['-', '+']);
        if (suffix >= 0)
        {
            value = value[..suffix];
        }

        return Version.TryParse(value, out version!);
    }

    public static bool IsNewer(string? candidate, string? current) =>
        TryParse(candidate, out var left) && TryParse(current, out var right) && left > right;

    public static string Normalize(string? text) =>
        TryParse(text, out var version) ? version.ToString() : text?.Trim() ?? string.Empty;
}
