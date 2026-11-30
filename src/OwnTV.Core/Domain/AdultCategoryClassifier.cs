using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OwnTV.Core.Domain;

/// <summary>
/// Conservative parental classifier for provider category names. IPTV exposes a category name but no
/// dependable adult flag, so only the category is inspected: applying these words to titles would
/// produce false positives such as "Sex and the City".
/// </summary>
public static partial class AdultCategoryClassifier
{
    public static bool IsAdult(string? categoryName)
    {
        if (string.IsNullOrWhiteSpace(categoryName))
        {
            return false;
        }

        var raw = Compact(categoryName.ToLowerInvariant());
        var folded = Compact(RemoveMarks(categoryName).ToLowerInvariant());
        return new[] { raw, folded }
            .Distinct(StringComparer.Ordinal)
            .Any(candidate => Markers().Any(marker => marker.IsMatch(StripSafePhrases(candidate))));
    }

    /// <summary>Category ids a kids profile must never see, including custom hidden names.</summary>
    public static HashSet<long> HiddenCategoryIds(
        IEnumerable<Category> categories,
        bool isKids,
        IReadOnlySet<string>? customHiddenNames = null) =>
        categories
            .Where(category =>
                (customHiddenNames?.Contains(category.Name) ?? false) ||
                (isKids && IsAdult(category.Name)))
            .Select(category => category.Id)
            .ToHashSet();

    /// <summary>Final access check for playback, downloads and deep links that bypass visible lists.</summary>
    public static bool Allows(bool isKids, string? categoryName) => !isKids || !IsAdult(categoryName);

    private static string StripSafePhrases(string value) => SafePhrases().Replace(value, " ");

    private static string RemoveMarks(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormD);
        return string.Concat(normalized.Where(character =>
            CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark));
    }

    private static string Compact(string value) => Whitespace().Replace(
        Symbols().Replace(value, " "), " ").Trim();

    [GeneratedRegex(@"\badult\s+swim\b")]
    private static partial Regex SafePhrases();

    [GeneratedRegex(@"[^\p{L}\p{N}+]")]
    private static partial Regex Symbols();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static Regex[] Markers() =>
    [
        AgeMarker(),
        WordMarker(),
        LocalizedWordMarker(),
        PhraseMarker(),
        ScriptMarker(),
        RatedMarker(),
    ];

    [GeneratedRegex(@"(?:^|\s)(?:18\+|\+18|21\+|\+21)(?:$|\s)")]
    private static partial Regex AgeMarker();

    [GeneratedRegex(@"\b(?:adult|adults|xxx|porn|porno|pornography|erotic|erotica|erotik|sex|sexy|playboy|hustler|redlight)\b")]
    private static partial Regex WordMarker();

    [GeneratedRegex(@"\b(?:adulte|adultes|adulto|adultos|adulti|erotica|eroticas|erotico|eroticos|volwassenen|vuxen|voksne|aikuisille)\b")]
    private static partial Regex LocalizedWordMarker();

    [GeneratedRegex(@"\b(?:dla\s+doros.ych|pro\s+dospele|pro\s+dospely|fur\s+erwachsene|para\s+adultos)\b")]
    private static partial Regex PhraseMarker();

    [GeneratedRegex(@"(?:yetiskin|для\s+взрослых|взрослые|للكبار|بالغين|成人|成年人|성인)")]
    private static partial Regex ScriptMarker();

    [GeneratedRegex(@"\brated\s+r\b")]
    private static partial Regex RatedMarker();
}
