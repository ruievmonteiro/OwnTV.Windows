using System.Globalization;
using System.Text;

namespace OwnTV.Core;

/// <summary>
/// Builds a sanitized FTS4 MATCH expression from raw user text, porting OwnTV_Core's
/// <c>SearchReader.ftsQuery</c>: the text is split at every character that is not a Unicode
/// letter (<c>\p{L}</c>) or decimal digit (<c>\p{Nd}</c>) and every token becomes a prefix
/// term joined by spaces (implicit AND). No case folding, diacritic removal or Unicode
/// normalization is applied here — the FTS4 <c>unicode61</c> tokenizer handles case and
/// diacritics at match time. Because only letters/digits survive, user-supplied FTS operators
/// (<c>OR</c>, <c>NOT</c>, <c>NEAR</c>, quotes, parentheses) become literal prefix terms and
/// cannot alter the expression structure.
/// </summary>
public static class FtsQuery
{
    /// <summary>
    /// The sanitized MATCH expression, or <c>null</c> when nothing tokenizable remains
    /// (empty or symbols-only input); callers fall back to their substring search then.
    /// </summary>
    /// <remarks>
    /// Tokenization walks <see cref="Rune"/>s with explicit Unicode categories instead of a
    /// <c>[^\p{L}\p{Nd}]+</c> regex: .NET regex character classes match UTF-16 code units and
    /// drop supplementary-plane letters (e.g. U+10400), while Kotlin/JVM regex matches by code
    /// point. Walking runes reproduces the Kotlin semantics exactly.
    /// </remarks>
    public static string? Build(string? query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return null;
        }

        var builder = new StringBuilder(query.Length + 8);
        var token = new StringBuilder();
        var any = false;

        void Flush()
        {
            if (token.Length == 0)
            {
                return;
            }

            if (any)
            {
                builder.Append(' ');
            }

            builder.Append(token).Append('*');
            token.Clear();
            any = true;
        }

        foreach (var rune in query.EnumerateRunes())
        {
            if (IsTokenRune(rune))
            {
                token.Append(rune.ToString());
            }
            else
            {
                Flush();
            }
        }

        Flush();
        return any ? builder.ToString() : null;
    }

    private static bool IsTokenRune(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
            or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
            or UnicodeCategory.DecimalDigitNumber;
}
