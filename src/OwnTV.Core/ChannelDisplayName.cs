using System.Text.RegularExpressions;

namespace OwnTV.Core;

/// <summary>
/// Display-only channel naming: drops trailing quality, codec and locale tags while
/// keeping the catalog name intact for search, tooltips and stream selection.
/// </summary>
public static class ChannelDisplayName
{
    private const string Tags = "FHD|UHD|HD|4K|SD|HEVC|H264|AV1|1080p|720p|PT|BR|EN|VIP";

    private static readonly Regex TrailingTag = new(
        @"(?:^|[\s\-–—|(\[]+)\s*(?:" + Tags + @")\s*[\)\]]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Only cleaned-up names are trimmed, so a real name ending in ')' is left alone.
    private static readonly char[] Debris = [' ', '\t', '-', '–', '—', '|', '(', '[', ')', ']'];

    /// <summary>Removes the trailing tags from one name; keeps the original if nothing is left.</summary>
    public static string Clean(string? name)
    {
        var stripped = Strip(name);
        return stripped.Length == 0 ? name?.Trim() ?? string.Empty : stripped;
    }

    private static string Strip(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var value = name.Trim();
        while (true)
        {
            var next = TrailingTag.Replace(value, string.Empty).TrimEnd(Debris);
            if (next.Length == value.Length)
            {
                return value;
            }

            value = next;
        }
    }

    /// <summary>Shortest cleaned variant name, with ordinal tie-break; empty when all are empty.</summary>
    public static string ShortestClean(IEnumerable<string?> names)
    {
        var best = string.Empty;
        foreach (var name in names)
        {
            var clean = Strip(name);
            if (clean.Length == 0)
            {
                continue;
            }

            if (best.Length == 0 ||
                clean.Length < best.Length ||
                (clean.Length == best.Length && string.CompareOrdinal(clean, best) < 0))
            {
                best = clean;
            }
        }

        return best;
    }
}
