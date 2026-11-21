using System.Globalization;
using System.Text;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Normalisation shared by writes and reads so that ordering and search are accent- and
/// case-insensitive without needing SQLite ICU.
/// </summary>
internal static class CatalogText
{
    private const char LikeEscape = '\\';

    /// <summary>Lowercase, diacritics removed, whitespace collapsed.</summary>
    internal static string Fold(string value)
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

    /// <summary>Builds a <c>LIKE ... ESCAPE '\'</c> pattern, or null when the term is empty.</summary>
    internal static string? LikePattern(string? search)
    {
        var folded = Fold(search ?? string.Empty);
        if (folded.Length == 0)
        {
            return null;
        }

        var builder = new StringBuilder(folded.Length + 3);
        builder.Append('%');
        foreach (var ch in folded)
        {
            if (ch is '%' or '_' or LikeEscape)
            {
                builder.Append(LikeEscape);
            }

            builder.Append(ch);
        }

        builder.Append('%');
        return builder.ToString();
    }
}
