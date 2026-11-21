using System.Text.RegularExpressions;

namespace OwnTV.Core.Domain;

/// <summary>
/// Safe category-name matcher used by source filters and by the settings preview.
/// Invalid or slow patterns are treated as non-matching instead of breaking the catalog.
/// </summary>
public static class CategoryNameFilter
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public static Regex? Compile(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return null;
        }

        try
        {
            return new Regex(pattern, Options, Timeout);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static bool IsValid(string? pattern) =>
        string.IsNullOrWhiteSpace(pattern) || Compile(pattern) is not null;

    public static bool IsMatch(string name, Regex? regex) =>
        regex is not null && SafeMatch(regex, name);

    private static bool SafeMatch(Regex regex, string name)
    {
        try
        {
            return regex.IsMatch(name);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
