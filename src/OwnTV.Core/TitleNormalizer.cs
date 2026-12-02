using System.Globalization;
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

    // Leading provider/language tag ending in a pipe or colon, e.g. "EN|", "4K|", "AR:", "VIP:".
    // Applied repeatedly to peel stacked tags ("EN| 4K| Movie" -> "Movie").
    private static readonly Regex PipeTag =
        new(@"^\s*[A-Z0-9+]{1,8}\s*[|:]\s*", RegexOptions.Compiled);

    // Leading provider/quality prefix that ends at a " - " separator, e.g. "4K-OSN+ - Title".
    private static readonly Regex DashPrefix =
        new(@"^\s*([0-9A-Z][0-9A-Z+\-]*(?:\s+[0-9A-Z+\-]+)*)\s+-\s+", RegexOptions.Compiled);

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

        var text = raw;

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
            text = PipeTag.Replace(text, string.Empty);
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
