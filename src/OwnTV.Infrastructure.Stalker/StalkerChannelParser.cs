using System.Text.Json;
using System.Xml.Linq;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>
/// Parses the channel list returned by a Stalker portal. JSON is the normal form;
/// XMLTV <c>&lt;channel&gt;</c> entries are accepted as a vendor fallback.
/// The EPG key is filled by <see cref="StalkerPortalSource"/> from the channel map.
/// </summary>
public static class StalkerChannelParser
{
    public static IReadOnlyList<StalkerChannel> Parse(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return [];
        }

        var text = payload.Trim();
        return text[0] is '[' or '{' ? ParseJson(text) : ParseXml(text);
    }

    private static IReadOnlyList<StalkerChannel> ParseJson(string text)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            var found = false;
            foreach (var name in new[] { "channels", "data", "items", "result" })
            {
                if (root.TryGetProperty(name, out var nested) && nested.ValueKind == JsonValueKind.Array)
                {
                    root = nested;
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return [];
            }
        }

        if (root.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var channels = new List<StalkerChannel>();
        foreach (var element in root.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = ReadString(element, "id", "channel_id", "number");
            var name = ReadString(element, "name", "title", "display_name");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var category = ReadString(element, "category", "group", "group_title", "tvgenres");
            channels.Add(new StalkerChannel(
                id.Trim(),
                id.Trim(),
                name.Trim(),
                string.IsNullOrWhiteSpace(category) ? null : category.Trim(),
                NullIfBlank(ReadString(element, "logo", "icon", "image")),
                ReadBool(element, "is_radio", "radio") ||
                category?.Contains("radio", StringComparison.OrdinalIgnoreCase) == true));
        }

        return channels;
    }

    private static IReadOnlyList<StalkerChannel> ParseXml(string text)
    {
        var document = XDocument.Parse(text, LoadOptions.None);
        var channels = new List<StalkerChannel>();
        foreach (var element in document.Descendants("channel"))
        {
            var id = ((string?)element.Attribute("id"))?.Trim();
            var name = element.Elements("display-name")
                .Select(node => node.Value.Trim())
                .FirstOrDefault(value => value.Length > 0);
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var category = element.Elements("category")
                .Select(node => node.Value.Trim())
                .FirstOrDefault(value => value.Length > 0);
            var logo = ((string?)element.Element("icon")?.Attribute("src"))?.Trim();

            channels.Add(new StalkerChannel(
                id,
                id,
                name,
                category,
                NullIfBlank(logo),
                category?.Contains("radio", StringComparison.OrdinalIgnoreCase) == true ||
                string.Equals((string?)element.Attribute("radio"), "true", StringComparison.OrdinalIgnoreCase)));
        }

        return channels;
    }

    private static string? ReadString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                continue;
            }

            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null
            };
        }

        return null;
    }

    private static bool ReadBool(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.True)
            {
                return true;
            }

            if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                var text = value.ToString();
                if (bool.TryParse(text, out var parsed))
                {
                    return parsed;
                }

                if (text == "1")
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
