using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>
/// Tolerant parser for Stalker VOD/series responses. Portals disagree on field names and
/// on whether episodes are an array or a season-keyed object, so every accessor has fallbacks.
/// </summary>
public static class StalkerVodParser
{
    public static IReadOnlyList<(string Id, string Title)> ParseCategories(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        using var document = JsonDocument.Parse(json);
        var result = new List<(string, string)>();
        foreach (var item in Items(Data(document.RootElement)))
        {
            var id = Text(item, "id", "category_id");
            var title = Text(item, "title", "name", "category_name");
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(title))
            {
                result.Add((id.Trim(), title.Trim()));
            }
        }

        return result;
    }

    public static IReadOnlyList<VodTitle> ParseList(
        string json,
        VodKind kind,
        string category,
        long sourceId,
        string providerName,
        string portalUrl) =>
        ParsePage(json, kind, category, sourceId, providerName, portalUrl).Titles;

    /// <summary>
    /// Reads one <c>get_ordered_list</c> response. Portals put the paging totals beside <c>data</c>,
    /// and some fila a show under VOD with <c>is_series</c> — that item is split into Series here.
    /// </summary>
    public static (int TotalItems, int MaxPageItems, IReadOnlyList<VodTitle> Titles) ParsePage(
        string json,
        VodKind kind,
        string category,
        long sourceId,
        string providerName,
        string portalUrl)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return (0, 0, []);
        }

        using var document = JsonDocument.Parse(json);
        var payload = Payload(document.RootElement);
        var total = Int(payload, "total_items", "total") ?? 0;
        var perPage = Int(payload, "max_page_items", "per_page") ?? 0;
        var result = new List<VodTitle>();

        foreach (var item in Items(Data(document.RootElement)))
        {
            var id = Text(item, "id", "vod_id", "series_id");
            var name = Text(item, "name", "o_name", "title");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var itemKind = IsTrue(item, "is_series") ? VodKind.Series : kind;
            var series = itemKind == VodKind.Series;
            var prefix = series ? "s:" : "m:";
            var added = Int64(item, "last_modified", "added", "created") ?? 0;
            var cmd = Text(item, "cmd", "file", "link");
            var stream = "stalkervod:" + (string.IsNullOrWhiteSpace(cmd)
                ? FallbackCmd(series, id.Trim(), string.Empty)
                : CmdCandidates(series, id.Trim(), cmd));
            result.Add(new VodTitle(
                new VodKey(sourceId, prefix + id.Trim()),
                itemKind,
                name.Trim(),
                category,
                stream,
                StalkerArt.ResolveUrl(Text(item, "screenshot_uri", "poster", "poster_url", "cover", "img", "thumbnail"), portalUrl),
                StalkerArt.ResolveUrl(Text(item, "backdrop", "background", "fanart"), portalUrl),
                Int(item, "year"),
                Double(item, "rating", "rating_imdb", "imdb_rating"),
                Int(item, "length", "duration", "runtime"),
                Text(item, "description", "plot", "overview"),
                GenresJson(Text(item, "genre", "genres", "cat_genre")),
                added > 10_000_000_000 ? added : added * 1000,
                providerName));
        }

        return (total, perPage, result);
    }

    /// <summary>Enriches one title from get_vod_info / get_series_info and returns its episodes.</summary>
    public static (VodTitle Title, IReadOnlyList<VodEpisode> Episodes) ParseInfo(
        string json,
        VodTitle title,
        string portalUrl)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return (title, []);
        }

        using var document = JsonDocument.Parse(json);
        var data = Data(document.RootElement);
        var info = Object(data, "info") ?? data;
        var movieData = Object(info, "movie_data") ?? info;
        var rawId = title.Key.NativeId[2..];
        var series = title.Kind == VodKind.Series;

        var poster = FirstUrl(
            portalUrl,
            Text(data, "movie_image", "poster", "cover", "image"),
            Text(info, "movie_image", "poster", "cover", "image"),
            Text(movieData, "movie_image", "poster", "cover", "image"));

        var backdrop = FirstUrl(
            portalUrl,
            Text(data, "backdrop", "background", "fanart"),
            Text(info, "backdrop", "background", "fanart"));

        var enriched = title with
        {
            PosterUrl = poster ?? title.PosterUrl,
            BackdropUrl = backdrop ?? title.BackdropUrl,
            Name = Text(movieData, "name", "title") ?? Text(info, "name", "title") ?? title.Name,
            Year = Int(movieData, "year") ?? Int(info, "year") ?? title.Year,
            Rating = Double(movieData, "rating_imdb", "rating", "imdb_rating") ??
                     Double(info, "rating_imdb", "rating", "imdb_rating") ?? title.Rating,
            DurationSecs = Int(movieData, "length", "duration", "runtime") ??
                           Int(info, "length", "duration", "runtime") ?? title.DurationSecs,
            Plot = Text(movieData, "description", "plot", "overview") ??
                   Text(info, "description", "plot", "overview") ?? title.Plot,
            GenresJson = GenresJson(Text(movieData, "genre", "genres") ?? Text(info, "genre", "genres")) ?? title.GenresJson
        };

        var episodes = new List<VodEpisode>();
        if (!series)
        {
            var file = string.Empty;
            foreach (var video in Items(Object(data, "videos") ?? Object(info, "videos") ?? default))
            {
                file = Text(video, "file", "cmd", "link", "url") ?? file;
            }

            if (!string.IsNullOrWhiteSpace(file))
            {
                enriched = enriched with { StreamUrl = "stalkervod:" + CmdCandidates(false, rawId, file) };
            }

            return (enriched, episodes);
        }

        var episodeNodes = new List<(int Season, JsonElement Node)>();
        var episodesNode = Object(data, "episodes") ?? Object(info, "episodes") ?? default;
        if (episodesNode.ValueKind == JsonValueKind.Array)
        {
            foreach (var node in episodesNode.EnumerateArray())
            {
                episodeNodes.Add((Int(node, "season", "season_number") ?? 1, node));
            }
        }
        else if (episodesNode.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in episodesNode.EnumerateObject())
            {
                var season = int.TryParse(property.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 1;
                if (property.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var node in property.Value.EnumerateArray())
                    {
                        episodeNodes.Add((season, node));
                    }
                }
            }
        }

        var order = 0;
        foreach (var (season, node) in episodeNodes)
        {
            var file = Text(node, "file", "cmd", "link", "url");
            if (string.IsNullOrWhiteSpace(file))
            {
                continue;
            }

            var episode = Int(node, "episode", "episode_number", "number") ?? ++order;
            var episodeName = Text(node, "title", "name") ?? $"Episode {episode}";
            var fingerprint = Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(file)).AsSpan(0, 6));
            episodes.Add(new VodEpisode(
                $"e:{rawId}:{season}:{episode}:{fingerprint}",
                title.Key,
                season,
                episode,
                episodeName,
                "stalkervod:" + CmdCandidates(true, rawId, file),
                StalkerArt.ResolveUrl(Text(node, "movie_image", "image", "still"), portalUrl),
                Text(node, "plot", "description"),
                Int(node, "length", "duration"),
                Text(node, "air_date", "aired", "date")));
        }

        return (enriched, episodes);
    }

    /// <summary>Resolves a create_link response into a playable URL, trying every candidate cmd.</summary>
    public static string? ResolveStream(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var js = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("js", out var node) ? node : root;
        var error = Text(js, "error");
        var cmd = Text(js, "cmd", "link", "url");
        if (string.IsNullOrWhiteSpace(cmd) ||
            (!string.IsNullOrWhiteSpace(error) &&
             !error.Equals("ok", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var index = cmd.IndexOf("ffmpeg ", StringComparison.OrdinalIgnoreCase);
        return (index >= 0 ? cmd[(index + 7)..] : cmd).Trim();
    }

    /// <summary>
    /// Port of the Core 1.0.73 <c>vodFileCmd</c>: the cmd <c>create_link</c> takes for one row of a
    /// film's file list, or null when the row is not a file of <paramref name="ownerId"/>. A row is
    /// a file when its <c>video_id</c> is the owner, it is flagged <c>is_file</c>, or its cmd already
    /// is a <c>/media/file_</c> path; a row naming another title never is. Files are linked as
    /// <c>/media/file_&lt;id&gt;.mpg</c> (the form a MAG box sends); a cmd that already is a
    /// <c>/media/</c> path is kept.
    /// </summary>
    public static string? VodFileCmd(JsonElement row, string ownerId)
    {
        var cmd = Text(row, "cmd");
        var path = cmd is null ? null : StalkerUris.StripCmdPrefix(cmd);
        var videoId = Text(row, "video_id");
        if (videoId is not null && videoId != ownerId.Trim())
        {
            return null;
        }

        var isFile = videoId is not null ||
            IsFlagSet(Text(row, "is_file")) ||
            path?.StartsWith("/media/file_", StringComparison.Ordinal) == true;
        if (!isFile)
        {
            return null;
        }

        if (path?.StartsWith("/media/", StringComparison.Ordinal) == true)
        {
            return cmd;
        }

        var id = Text(row, "id");
        return id is null ? cmd : $"/media/file_{id}.mpg";
    }

    /// <summary>
    /// Port of the Core file lookup result: the first file cmd of <paramref name="ownerId"/>, plus
    /// whether the portal answered with rows but none is a file of that title (an Xtream-backed
    /// portal ignoring <c>movie_id</c> and listing catalogue titles — linking one would play
    /// another film).
    /// </summary>
    public static (string? Cmd, bool ListsOtherTitles) ParseVodFileLookup(string json, string ownerId)
    {
        using var document = JsonDocument.Parse(json);
        var rows = Items(Data(document.RootElement)).ToList();
        var cmd = rows.Select(row => VodFileCmd(row, ownerId)).FirstOrDefault(value => value is not null);
        return (cmd, cmd is null && rows.Count > 0);
    }

    private static bool IsFlagSet(string? raw) =>
        raw?.Trim() is { } value && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    private static JsonElement Payload(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("js", out var js) ? js : root;

    private static JsonElement Data(JsonElement root)
    {
        root = Payload(root);
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)
            ? data
            : root;
    }

    private static bool IsTrue(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var value))
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => value.GetRawText() != "0",
            JsonValueKind.String => value.GetString() is { } text &&
                (text.Equals("1", StringComparison.Ordinal) ||
                 text.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                 text.Equals("yes", StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
    }

    private static IEnumerable<JsonElement> Items(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
            {
                yield return item;
            }
        }
        else if (node.ValueKind == JsonValueKind.Object)
        {
            // Some portals return a map keyed by id instead of an array.
            foreach (var property in node.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Object)
                {
                    yield return property.Value;
                }
            }
        }
    }

    private static JsonElement? Object(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Object
            ? value
            : null;

    private static string? Text(JsonElement node, params string[] names)
    {
        if (node.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (!node.TryGetProperty(name, out var value))
            {
                continue;
            }

            var text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text.Trim();
            }
        }

        return null;
    }

    private static int? Int(JsonElement node, params string[] names)
    {
        var text = Text(node, names);
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static long? Int64(JsonElement node, params string[] names)
    {
        var text = Text(node, names);
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static double? Double(JsonElement node, params string[] names)
    {
        var text = Text(node, names)?.Replace(',', '.');
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static string? GenresJson(string? genres)
    {
        if (string.IsNullOrWhiteSpace(genres))
        {
            return null;
        }

        var values = genres.Split([';', '|', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return values.Length == 0
            ? null
            : JsonSerializer.Serialize(values);
    }

    private static string? FirstUrl(string portalUrl, params string?[] values)
    {
        foreach (var value in values)
        {
            var resolved = StalkerArt.ResolveUrl(value, portalUrl);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }
        }

        return null;
    }

    private static string FallbackCmd(bool series, string id, string file) =>
        series
            ? "series " + id + " " + file + " filename:none"
            : "vod_id " + id + " filename:" + (string.IsNullOrWhiteSpace(file) ? "none" : file);

    private static string CmdCandidates(bool series, string id, string file)
    {
        var candidates = new List<string>();
        if (file.StartsWith("vod_id ", StringComparison.OrdinalIgnoreCase) ||
            file.StartsWith("series ", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(file);
        }
        else
        {
            candidates.Add(file);
            candidates.Add(FallbackCmd(series, id, System.IO.Path.GetFileName(file)));
        }

        return string.Join("\n", candidates);
    }
}
