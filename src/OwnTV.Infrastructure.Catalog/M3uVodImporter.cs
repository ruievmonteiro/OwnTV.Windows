using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// Picks VOD entries out of an M3U playlist. Live entries are untouched: only groups
/// explicitly named as movies/films/series/VOD are imported into the video library.
/// </summary>
public sealed partial class M3uVodImporter(StorageDatabase database) : IVodImporter
{
    private readonly StorageDatabase _database = database;

    [GeneratedRegex(@"(?<series>.+?)\s*[Ss](?<season>\d{1,2})[Ee](?<episode>\d{1,3})\b", RegexOptions.CultureInvariant)]
    private static partial Regex EpisodePattern();

    public async Task<VodImportResult> ImportAsync(VodImportRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Content is null && string.IsNullOrWhiteSpace(request.FilePath))
        {
            throw new ArgumentException("An M3U stream or file path is required.", nameof(request));
        }

        Stream? stream = request.Content;
        var ownsStream = false;
        try
        {
            if (stream is null)
            {
                stream = File.OpenRead(request.FilePath!);
                ownsStream = true;
            }

            var sourceName = request.SourceName;
            var writer = new CatalogWriter(_database);
            var catalogSource = await writer.EnsureSourceAsync(
                new CatalogSourceDescriptor(sourceName, "vod-m3u", null, null), ct).ConfigureAwait(false);

            var titles = new Dictionary<string, VodTitle>(StringComparer.Ordinal);
            var episodes = new List<VodEpisode>();
            var line = 0;

            await foreach (var entry in M3uPlaylistParser.ParseAsync(stream, ct).ConfigureAwait(false))
            {
                line++;
                if (!IsVod(entry))
                {
                    continue;
                }

                var category = string.IsNullOrWhiteSpace(entry.GroupTitle)
                    ? VodGroupFromName(entry.Name)
                    : entry.GroupTitle.Trim();
                var match = EpisodePattern().Match(entry.Name);
                var seriesName = match.Success ? match.Groups["series"].Value.Trim() : entry.Name.Trim();
                var key = StableHash(entry.TvgId is { Length: > 0 } ? entry.TvgId : entry.Url);
                var nativeId = "m:" + key;
                var kind = match.Success || LooksLikeSeries(category)
                    ? VodKind.Series
                    : VodKind.Movie;

                var title = new VodTitle(
                    new VodKey(catalogSource.Id, nativeId),
                    kind,
                    seriesName,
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
                    sourceName);

                request.Progress?.Report(new PlaylistImportProgress(line, line, titles.Count, entry.Name));

                if (match.Success)
                {
                    var season = int.Parse(match.Groups["season"].Value, CultureInfo.InvariantCulture);
                    var episode = int.Parse(match.Groups["episode"].Value, CultureInfo.InvariantCulture);
                    var seriesId = "series:" + StableHash(seriesName);
                    titles[seriesId] = new VodTitle(
                        new VodKey(catalogSource.Id, seriesId),
                        VodKind.Series,
                        seriesName,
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
                    episodes.Add(new VodEpisode(
                        "e:" + key,
                        new VodKey(catalogSource.Id, seriesId),
                        season,
                        episode,
                        entry.Name.Trim(),
                        entry.Url,
                        entry.LogoUrl,
                        null,
                        null,
                        null));
                }
                else
                {
                    titles.TryAdd(nativeId, title);
                }
            }

            var titleList = titles.Values.ToArray();
            var episodeList = episodes
                .GroupBy(e => e.NativeId, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToArray();

            return request.ReplaceExisting
                ? await new SqliteVodWriter(_database).ReplaceSourceAsync(catalogSource.Id, sourceName, titleList, episodeList, ct).ConfigureAwait(false)
                : new VodImportResult(titleList.Length, episodeList.Length,
                    titleList.Select(t => t.CategoryName).Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            if (ownsStream && stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public static bool LooksLikeSeries(string? group) =>
        Contains(group, "series") || Contains(group, "serie") || Contains(group, "shows") || Contains(group, "tvshows");

    private static bool IsVod(M3uEntry entry)
    {
        var group = entry.GroupTitle ?? string.Empty;
        if (Contains(group, "movie") || Contains(group, "film") || Contains(group, "vod") ||
            Contains(group, "series") || Contains(group, "serie") || Contains(group, "show"))
        {
            return true;
        }

        return EpisodePattern().IsMatch(entry.Name);
    }

    private static string VodGroupFromName(string name) =>
        EpisodePattern().IsMatch(name) ? "Series" : "Movies";

    private static bool Contains(string? value, string needle) =>
        !string.IsNullOrEmpty(value) && value.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static string StableHash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 10));
}
