using System.Text.RegularExpressions;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Helpers that must stay byte-compatible with OwnTV_Core's database behaviour.
/// </summary>
public static partial class MobileText
{
    /// <summary>
    /// The form names are sorted and searched by in Mobile: lowercased with full Unicode case
    /// mapping. SQLite's <c>LOWER()</c>/<c>LIKE</c> fold ASCII only, which is why the column exists.
    /// </summary>
    public static string NameKey(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.ToLowerInvariant();
    }

    /// <summary>
    /// Folded title key used by recording rules ("every showing of this title"), matching Mobile's
    /// <c>RecordingRuleMatcher.fold</c>: trim, strip trailing tags and episode suffixes, Unicode
    /// lowercase, remove apostrophes, punctuation runs → single space.
    /// </summary>
    public static string TitleKey(string title)
    {
        ArgumentNullException.ThrowIfNull(title);

        var text = title.Trim();

        // Repeatedly, because providers stack them: "The News (HD) [S2 E4]".
        while (true)
        {
            var stripped = TrailingTagRegex().Replace(text, string.Empty).Trim();
            if (stripped == text || stripped.Length == 0)
            {
                break;
            }

            text = stripped;
        }

        text = EpisodeSuffixRegex().Replace(text, string.Empty).Trim();

        // Apostrophes are removed rather than turned into a space, so `Marvel's` and `Marvels`
        // fold together. Every other punctuation mark becomes a space.
        var folded = ApostropheRegex().Replace(text.ToLowerInvariant(), string.Empty);
        folded = PunctuationRegex().Replace(folded, " ");
        return WhitespaceRegex().Replace(folded, " ").Trim();
    }

    [GeneratedRegex("[\\[(][^\\[\\]()]*[\\])]\\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingTagRegex();

    [GeneratedRegex("\\s*[-–—:]\\s*(?:episode|ep\\.?|part|pt\\.?)\\s*\\d+\\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpisodeSuffixRegex();

    [GeneratedRegex("['‘’ʼ′]", RegexOptions.CultureInvariant)]
    private static partial Regex ApostropheRegex();

    [GeneratedRegex("[^\\p{L}\\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex PunctuationRegex();

    [GeneratedRegex("\\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
