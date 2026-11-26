using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Catalog;

public sealed record M3uVodCollection(
    IReadOnlyList<VodTitle> Titles,
    IReadOnlyList<VodEpisode> Episodes);

/// <summary>
/// Turns classified M3U entries into VOD rows. Shared by the VOD-only importer and by the
/// full library import so a playlist is parsed once and treated the same way everywhere.
/// </summary>
public static partial class M3uVodCollector
{
    [GeneratedRegex(@"(?<series>.+?)\s*[Ss](?<season>\d{1,4})\s*[.\-_ ]?\s*[Ee](?<episode>\d{1,4})\b", RegexOptions.CultureInvariant)]
    private static partial Regex SeasonEpisodePattern();

    [GeneratedRegex(@"(?<series>.+?)\bSeason\s*(?<season>\d{1,4})\s*[.,:\-_ ]*\s*(?:Episode|Ep\.?)\s*(?<episode>\d{1,4})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SeasonWordsPattern();

    [GeneratedRegex(@"(?<series>.+?)\b(?<season>\d{1,2})x(?<episode>\d{1,3})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SeasonAltPattern();

    public static M3uVodCollection Collect(
        IEnumerable<M3uEntry> entries,
        long sourceId,
        string sourceName)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);

        var titles = new Dictionary<string, VodTitle>(StringComparer.Ordinal);
        var episodes = new Dictionary<string, VodEpisode>(StringComparer.Ordinal);
        var episodeOrder = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            if (!IsVodEntry(entry))
            {
                continue;
            }

            var category = string.IsNullOrWhiteSpace(entry.GroupTitle)
                ? entry.IsSeries ? "Series" : "Movies"
                : entry.GroupTitle.Trim();
            var season = 0;
            var episodeNumber = 0;
            var seriesName = string.Empty;
            var match = false;
            if (entry.IsSeries)
            {
                match = MatchEpisode(entry.Name, out season, out episodeNumber, out seriesName);
            }

            var isSeries = entry.IsSeries;
            var nativeId = "m:" + StableHash(entry.TvgId is { Length: > 0 } ? entry.TvgId : entry.Url);

            if (!isSeries)
            {
                titles.TryAdd(nativeId, new VodTitle(
                    new VodKey(sourceId, nativeId),
                    VodKind.Movie,
                    entry.Name.Trim(),
                    category,
                    entry.Url,
                    entry.LogoUrl,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    0,
                    sourceName));
                continue;
            }

            var showName = match ? seriesName : entry.Name.Trim();
            var seriesId = "series:" + StableHash(showName);
            if (!titles.TryGetValue(seriesId, out var show))
            {
                show = new VodTitle(
                    new VodKey(sourceId, seriesId),
                    VodKind.Series,
                    showName,
                    category,
                    string.Empty,
                    entry.LogoUrl,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    0,
                    sourceName);
                titles.Add(seriesId, show);
            }

            var number = match && episodeNumber > 0
                ? episodeNumber
                : episodeOrder.GetValueOrDefault(seriesId) + 1;
            episodeOrder[seriesId] = number;
            var episodeId = "e:" + StableHash(entry.Url);
            episodes.TryAdd(episodeId, new VodEpisode(
                episodeId,
                new VodKey(sourceId, seriesId),
                match && season > 0 ? season : 1,
                number,
                entry.Name.Trim(),
                entry.Url,
                entry.LogoUrl,
                null,
                null,
                null));
        }

        return new M3uVodCollection([.. titles.Values], [.. episodes.Values]);
    }

    /// <summary>Explicit VOD tags, VOD group titles and single video files qualify as video library entries.</summary>
    public static bool IsVodEntry(M3uEntry entry) => entry.IsVod;

    private static bool MatchEpisode(string name, out int season, out int episode, out string series)
    {
        foreach (var pattern in new[] { SeasonEpisodePattern(), SeasonWordsPattern(), SeasonAltPattern() })
        {
            var match = pattern.Match(name);
            if (!match.Success)
            {
                continue;
            }

            series = match.Groups["series"].Value.Trim(' ', '-', '.', '_', ':');
            season = Parse(match.Groups["season"].Value);
            episode = Parse(match.Groups["episode"].Value);
            if (series.Length > 0)
            {
                return true;
            }
        }

        season = 0;
        episode = 0;
        series = string.Empty;
        return false;
    }

    private static int Parse(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : 0;

    private static string StableHash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 10));
}
