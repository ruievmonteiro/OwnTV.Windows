using System.Globalization;
using System.Text;

namespace OwnTV.Core;

/// <summary>
/// Accent- and case-insensitive text matching shared by catalog and guide searches.
/// Kept in Core so both the storage layer and the UI use the same folding rules.
/// </summary>
public static class TextSearch
{
    /// <summary>Lowercase, diacritics removed, whitespace collapsed.</summary>
    public static string Fold(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        var lastWasSpace = true;

        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (lastWasSpace)
                {
                    continue;
                }

                builder.Append(' ');
                lastWasSpace = true;
                continue;
            }

            builder.Append(char.ToLowerInvariant(ch));
            lastWasSpace = false;
        }

        return builder.ToString().Trim();
    }

    /// <summary>True when any field contains the folded search term.</summary>
    public static bool Matches(string? search, params string?[] fields) =>
        MatchesFolded(Fold(search), fields);

    /// <summary>Matches a term that was already folded once, avoiding per-row folding.</summary>
    public static bool MatchesFolded(string foldedSearch, params string?[] fields)
    {
        if (foldedSearch.Length == 0)
        {
            return true;
        }

        foreach (var field in fields)
        {
            if (Fold(field).Contains(foldedSearch, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
