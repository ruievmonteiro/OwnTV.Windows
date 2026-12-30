using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OwnTV.Core;

/// <summary>
/// Cleans messy IPTV VOD titles into a searchable query plus an extracted year. Providers ship
/// titles such as <c>EN| The Movie Name (2021) [HD] (MULTI-SUB)</c>; prefixes, quality tags and
/// embedded years all confuse a direct comparison. This strips the noise so Trending matching can
/// compare the remaining title only.
/// Ported from the mobile core's <c>TitleNormalizer</c> so both apps agree on a signature.
/// </summary>
public static class TitleNormalizer
{
    public readonly record struct Normalized(string Query, int? Year);

    // Leading provider/language tag ending in a pipe or colon, e.g. "EN|", "4K|", "AR:", "VIP:",
    // or hyphenated compound tags like "AR-ST:", "AR-EG:", "4K-AR:" (see StripPipeTag).
    // Applied repeatedly to peel stacked tags ("EN| 4K| Movie" -> "Movie").
    private static readonly Regex PipeTag =
        new(@"^\s*([A-Z0-9+]{1,8}(?:-[A-Z0-9+]{1,8}){0,2})\s*[|:]\s*", RegexOptions.Compiled);

    // Upper-case words a compound tag is made of besides two-letter codes and anything with a digit.
    private static readonly HashSet<string> TagWords =
        new(StringComparer.Ordinal) { "HD", "SD", "FHD", "UHD", "HEVC", "VIP", "MULTI", "SUB", "DUB", "LAT" };

    // Leading provider/quality prefix that ends at a " - " separator, e.g. "4K-OSN+ - Title".
    private static readonly Regex DashPrefix =
        new(@"^\s*([0-9A-Z][0-9A-Z+\-]*(?:\s+[0-9A-Z+\-]+)*)\s+[-–—]\s+", RegexOptions.Compiled);

    // Bracketed / parenthesised tags: [HD], (MULTI-SUB), {1080p}. Years are handled separately.
    private static readonly Regex BracketTag =
        new(@"[\[{(][^\[\]{}()]*[\]})]", RegexOptions.Compiled);

    // Standalone quality / release markers anywhere in the title.
    private static readonly Regex QualityMarker = new(
        @"(?i)\b(4k|uhd|fhd|hd|sd|hevc|h\.?265|h\.?264|x265|x264|hdr10?\+?|dolby|atmos|" +
        @"multi[- ]?sub|multisub|dual[- ]?audio|remux|web[- ]?dl|webrip|bluray|bdrip|dvdrip|hdrip|" +
        @"imax|extended|uncut|remastered|vip|" +
        @"vostfr|vost|vf|subbed|dubbed|dublado|legendado|castellano|truefrench|hdlight|" +
        @"10bit|8bit|60fps|50fps|aac|e?ac3|dts|ddp?|[257]\.1|hdtc|hdcam|camrip)\b",
        RegexOptions.Compiled);

    // Trailing season/episode tail on a series name: "Breaking Bad S05", "Loki Season 2".
    private static readonly Regex SeasonEpisodeTail = new(
        @"(?i)[\s\-–—:._]*(?:(?:season|saison|temporada|staffel)\s*\d{1,2}|s\d{1,2})" +
        @"(?:\s*(?:e|ep|episode|x)\s*\d{1,4})?\s*$",
        RegexOptions.Compiled);

    // Trailing UPPERCASE language tag providers append ("Movie Name FR", "Show LAT").
    private static readonly Regex TrailingLanguageTag =
        new(@"\s+(?:FR|EN|DE|ES|PT|NL|PL|TR|AR|RU|LAT|SUB|DUB|MULTI)$", RegexOptions.Compiled);

    // Trailing upper-case cinema-recording tag after a dash ("Tum Mere Ho - CAM").
    private static readonly Regex TrailingReleaseTag =
        new(@"\s+[-–—]\s+(?:CAM|TS|HDTS|TC|PRE-?DVD)$", RegexOptions.Compiled);

    // A 4-digit year, optionally in parens/brackets: (2021), [1999], 2015.
    private static readonly Regex YearPattern =
        new(@"[\[(]?\b(19\d{2}|20\d{2})\b[\])]?", RegexOptions.Compiled);

    private static readonly Regex EmojiFlag =
        new(@"[\uD83C][\uDDE6-\uDDFF]", RegexOptions.Compiled);

    private static readonly Regex MultiSpace = new(@"\s{2,}", RegexOptions.Compiled);

    private static readonly Regex EdgeJunk =
        new(@"^[\s\-–—|:._]+|[\s\-–—|:._]+$", RegexOptions.Compiled);

    private static readonly char[] Dashes = ['-', '–', '—'];

    /// <summary>Canonical title and the last year found in the raw provider name.</summary>
    public static Normalized Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new Normalized(string.Empty, null);
        }

        // A no-break space is not `\s` to these patterns, and some panels put one after "FR -".
        var text = NormalizeOddSpaces(raw);

        // 1. Extract a year (prefer the last one — series often carry a leading channel number).
        int? year = null;
        foreach (Match match in YearPattern.Matches(text))
        {
            if (int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
                parsed is >= 1900 and <= 2099)
            {
                year = parsed;
            }
        }

        // 2. Strip leading provider/language tags repeatedly.
        string previous;
        do
        {
            previous = text;
            text = StripPipeTag(text);
            text = StripDashPrefix(text);
        }
        while (!string.Equals(text, previous, StringComparison.Ordinal));

        // 3. Remove bracketed tags, quality markers, flags and any remaining year token.
        text = BracketTag.Replace(text, " ");
        text = QualityMarker.Replace(text, " ");
        text = YearPattern.Replace(text, " ");
        text = EmojiFlag.Replace(text, " ");

        // 3b. Peel trailing season/episode tails and language tags, never down to an empty query.
        var beforeTails = text;
        do
        {
            previous = text;
            text = SeasonEpisodeTail.Replace(text.TrimEnd(), string.Empty);
            text = TrailingLanguageTag.Replace(text, string.Empty);
            text = StripReleaseTag(text);
        }
        while (!string.Equals(text, previous, StringComparison.Ordinal));

        if (string.IsNullOrWhiteSpace(text))
        {
            text = beforeTails;
        }

        // 3c. A translation after a Latin-script title ("Red Sonja <other script>") is not part
        //     of the title TMDB knows. A title with no Latin letter at all is left whole.
        text = StripTrailingOtherScript(text);

        // 4. Collapse separators/whitespace and trim edge junk.
        text = text.Replace('_', ' ').Replace('.', ' ');
        text = MultiSpace.Replace(text, " ");
        text = EdgeJunk.Replace(text, string.Empty).Trim();

        return new Normalized(text, year);
    }

    /// <summary>Rough quality rank used to pick the best variant when a provider ships several.</summary>
    public static int QualityRank(string? raw)
    {
        var folded = TextSearch.Fold(raw);
        if (folded.Length == 0)
        {
            return 0;
        }

        if (folded.Contains("4k", StringComparison.Ordinal) ||
            folded.Contains("uhd", StringComparison.Ordinal))
        {
            return 3;
        }

        if (folded.Contains("fhd", StringComparison.Ordinal) ||
            folded.Contains("1080", StringComparison.Ordinal) ||
            folded.Contains("720", StringComparison.Ordinal) ||
            Regex.IsMatch(folded, @"\bhd\b"))
        {
            return 2;
        }

        return folded.Contains("sd", StringComparison.Ordinal) ||
               folded.Contains("480", StringComparison.Ordinal)
            ? 1
            : 0;
    }

    private static readonly char[] OddSpaces = ['\u00A0', '\u2007', '\u202F'];

    private static string NormalizeOddSpaces(string raw)
    {
        if (raw.IndexOfAny(OddSpaces) < 0)
        {
            return raw;
        }

        var chars = raw.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] is '\u00A0' or '\u2007' or '\u202F')
            {
                chars[i] = ' ';
            }
        }

        return new string(chars);
    }

    /// <summary>
    /// Strip one leading "TAG|" or "TAG:". A hyphen-joined tag counts only when every part
    /// looks like a tag — a two-letter code, a quality word, or something with a digit or
    /// '+' — so an upper-case title such as "X-MEN: Apocalypse" keeps its name.
    /// </summary>
    private static string StripPipeTag(string value)
    {
        var match = PipeTag.Match(value);
        if (!match.Success)
        {
            return value;
        }

        var parts = match.Groups[1].Value.Split('-');
        var isTag = parts.Length == 1 || parts.All(part =>
            part.Length == 2 || TagWords.Contains(part) || part.Any(ch => char.IsDigit(ch) || ch == '+'));
        return isTag ? value[match.Length..] : value;
    }

    /// <summary>Cuts what follows the last Latin-script word when that tail holds other-script letters.</summary>
    private static string StripTrailingOtherScript(string value)
    {
        var lastLatinEnd = -1;
        var index = 0;
        while (index < value.Length)
        {
            var rune = Rune.GetRuneAt(value, index);
            var consumed = rune.Utf16SequenceLength;
            if (consumed == 0)
            {
                break;
            }

            if (Rune.IsLetter(rune) && IsLatinLetter(rune))
            {
                lastLatinEnd = index + consumed;
            }

            index += consumed;
        }

        if (lastLatinEnd < 0)
        {
            return value;
        }

        var end = lastLatinEnd;
        while (end < value.Length && !char.IsWhiteSpace(value[end]))
        {
            end++;
        }

        var scan = end;
        while (scan < value.Length)
        {
            var rune = Rune.GetRuneAt(value, scan);
            var consumed = rune.Utf16SequenceLength;
            if (consumed == 0)
            {
                break;
            }

            if (Rune.IsLetter(rune))
            {
                return value[..scan].TrimEnd();
            }

            scan += consumed;
        }

        return value;
    }

    private static bool IsLatinLetter(Rune rune)
    {
        var v = rune.Value;
        return (v is >= 0x41 and <= 0x5A or >= 0x61 and <= 0x7A or 0xAA or 0xBA
            or >= 0xC0 and <= 0xFF and not (0xD7 or 0xF7)
            or >= 0x100 and <= 0x24F
            or >= 0x1E00 and <= 0x1EFF
            or >= 0x2C60 and <= 0x2C7F
            or >= 0xA720 and <= 0xA7FF
            or >= 0xAB30 and <= 0xAB6F
            or >= 0xFF21 and <= 0xFF3A
            or >= 0xFF41 and <= 0xFF5A);
    }

    private static string StripReleaseTag(string value) =>
        value.IndexOfAny(Dashes) < 0 ? value : TrailingReleaseTag.Replace(value, string.Empty);

    private static string StripDashPrefix(string value)
    {
        var match = DashPrefix.Match(value);
        if (!match.Success)
        {
            return value;
        }

        var prefix = match.Groups[1].Value.Trim();
        var providerLike = prefix.Any(ch => char.IsDigit(ch) || ch == '+') || !prefix.Contains(' ');
        return providerLike ? value[match.Length..] : value;
    }
}
