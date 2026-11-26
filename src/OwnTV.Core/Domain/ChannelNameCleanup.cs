using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace OwnTV.Core.Domain;

/// <summary>One playlist's "Clean channel names" choice.</summary>
public sealed record ChannelNameCleanupSettings(bool Enabled = false, string? Strip = null)
{
    public static ChannelNameCleanupSettings Default { get; } = new();
}

/// <summary>
/// The standing per-playlist name cleanup. Mirrors the mobile app's sync-time rules: a country
/// prefix, quality tags at the end, and the user's own words at either end. The raw name is kept
/// when nothing applies or the result would be blank.
/// </summary>
public static class ChannelNameCleanup
{
    private const string Separators = @"[\s|:\-–—·]*";
    private const string CountryTag = @"^(?:\|?[A-Za-z]{2,4}\s*\||\[[A-Za-z]{2,4}]|\([A-Za-z]{2,4}\))";
    private const string QualityTokens =
        "4K|8K|UHD|FHD|QHD|HD|SD|HDR|HEVC|H265|H264|2160P|1080P|1080I|720P|576P|480P";

    private static readonly Regex BarCountry = new(
        @"^([A-Z]{2,3})\s*\|\s*",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ColonCountry = new(
        @"^([A-Z]{2}):\s*",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CountryPrefixRule = new(
        CountryTag + Separators,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex QualitySuffixRule = new(
        @"(?:" + Separators + @"(?<![\p{L}\p{N}])[\[(]?(?:" + QualityTokens + @")[\])]?)+" + Separators + "$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<string, Rules> RulesByStrip = new(StringComparer.Ordinal);
    private const int CacheMax = 32;

    private sealed record Rules(Regex? Prefix, Regex? Suffix);

    /// <summary>The cleaned name, or the untouched raw one when no rule applies.</summary>
    public static string Clean(string? raw, ChannelNameCleanupSettings? settings)
    {
        if (string.IsNullOrEmpty(raw) || settings is not { Enabled: true })
        {
            return raw ?? string.Empty;
        }

        var trimmed = raw.Trim();
        var name = WithoutCountryPrefix(trimmed);
        var rules = RulesFor(settings.Strip);
        if (rules.Prefix is not null)
        {
            name = rules.Prefix.Replace(name, string.Empty);
        }

        if (rules.Suffix is not null)
        {
            name = rules.Suffix.Replace(name, string.Empty);
        }

        name = CountryPrefixRule.Replace(name, string.Empty);
        name = QualitySuffixRule.Replace(name, string.Empty).Trim();

        return name.Length == 0 || string.Equals(name, trimmed, StringComparison.Ordinal)
            ? raw
            : name;
    }

    private static string WithoutCountryPrefix(string raw)
    {
        var bar = BarCountry.Match(raw);
        if (bar.Success)
        {
            return raw[bar.Length..];
        }

        var colon = ColonCountry.Match(raw);
        return colon.Success && IsCountry(colon.Groups[1].Value)
            ? raw[colon.Length..]
            : raw;
    }

    private static bool IsCountry(string code) =>
        !string.Equals(code, "TV", StringComparison.OrdinalIgnoreCase) &&
        (string.Equals(code, "UK", StringComparison.OrdinalIgnoreCase) || CountryCodes.Contains(code));

    private static readonly HashSet<string> CountryCodes = BuildCountryCodes();

    private static HashSet<string> BuildCountryCodes()
    {
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            try
            {
                codes.Add(new RegionInfo(culture.Name).TwoLetterISORegionName);
            }
            catch (ArgumentException)
            {
                // Some culture names have no region (e.g. script-only neutral cultures).
            }
        }

        return codes;
    }

    private static Rules RulesFor(string? strip)
    {
        var key = strip?.Trim() ?? string.Empty;
        if (RulesByStrip.Count > CacheMax)
        {
            RulesByStrip.Clear();
        }

        return RulesByStrip.GetOrAdd(key, static value =>
        {
            var words = string.Join("|", value.Split(';')
                .Select(word => word.Trim())
                .Where(word => word.Length > 0)
                .Select(Regex.Escape));
            if (words.Length == 0)
            {
                return new Rules(null, null);
            }

            var options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
            var prefix = new Regex(
                "^" + Separators + "(?:" + words + @")(?![\p{L}\p{N}])" + Separators,
                options);
            var suffix = new Regex(
                Separators + @"(?<![\p{L}\p{N}])(?:" + words + ")" + Separators + "$",
                options);
            return new Rules(prefix, suffix);
        });
    }
}
