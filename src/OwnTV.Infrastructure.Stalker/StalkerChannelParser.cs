using System.Text.Json;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker;

public static class StalkerChannelParser
{
    /// <summary>Reads the id → title map returned by the portal's <c>get_genres</c> action.</summary>
    public static IReadOnlyDictionary<string, string> ParseGenres(string json)
    {
        var genres = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
        {
            return genres;
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var js = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("js", out var node)
            ? node
            : root;

        var items = js.ValueKind == JsonValueKind.Object &&
                    js.TryGetProperty("data", out var data) &&
                    data.ValueKind == JsonValueKind.Array
            ? data
            : js.ValueKind == JsonValueKind.Array ? js : default;

        if (items.ValueKind != JsonValueKind.Array)
        {
            // Older portals return a plain id → title map instead of a data array.
            if (js.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in js.EnumerateObject())
                {
                    var title = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString()
                        : property.Value.ValueKind == JsonValueKind.Object
                            ? String(property.Value, "title") ?? String(property.Value, "name")
                            : null;
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        genres[property.Name] = title.Trim();
                    }
                }
            }

            return genres;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = TextOrNumber(item, "id");
            var title = String(item, "title") ?? String(item, "name");
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(title))
            {
                genres[id.Trim()] = title.Trim();
            }
        }

        return genres;
    }

    public static IReadOnlyList<StalkerChannel> Parse(
        string json,
        IReadOnlyDictionary<string, string>? channelMap = null,
        IReadOnlyDictionary<string, string>? genres = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("js", out var js))
        {
            return [];
        }

        IEnumerable<JsonElement> items = js.ValueKind switch
        {
            JsonValueKind.Object when js.TryGetProperty("data", out var data) &&
                                      data.ValueKind == JsonValueKind.Array => data.EnumerateArray(),
            JsonValueKind.Array => js.EnumerateArray(),
            _ => []
        };

        var epgKeysById = channelMap?
            .GroupBy(pair => pair.Value, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Key, StringComparer.Ordinal);

        var channels = new List<StalkerChannel>();
        foreach (var item in items)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = String(item, "id") ?? String(item, "ch_id");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            var name = String(item, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var epgKey = epgKeysById is not null && epgKeysById.TryGetValue(id, out var mapped)
                ? mapped
                : String(item, "xmltv_id") ?? id;

            var genreId = String(item, "tv_genre_id") ?? FirstCategoryId(item);
            var category = genreId is not null && genres is not null && genres.TryGetValue(genreId.Trim(), out var title)
                ? title
                : FirstGenre(String(item, "genres_str"));

            channels.Add(new StalkerChannel(
                id,
                epgKey,
                name.Trim(),
                category,
                String(item, "logo"),
                false,
                String(item, "cmd") ?? string.Empty));
        }

        return channels;
    }

    private static string? String(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? TextOrNumber(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value)
            ? value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null
            : null;

    private static string? FirstCategoryId(JsonElement item)
    {
        if (!item.TryGetProperty("cat_id", out var value))
        {
            return null;
        }

        if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            return value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in value.EnumerateArray())
            {
                if (element.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                {
                    var id = element.ValueKind == JsonValueKind.String
                        ? element.GetString()
                        : element.GetRawText();
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        return id;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>Portals often pack several genres in one string; the first one is the primary category.</summary>
    private static string? FirstGenre(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        var separator = text.IndexOfAny([',', ';', '|']);
        var first = (separator >= 0 ? text[..separator] : text).Trim();
        return first.Length == 0 ? null : first;
    }
}
