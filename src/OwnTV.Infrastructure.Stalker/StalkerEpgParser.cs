using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>
/// Parses EPG data returned by Stalker's <c>get_epg_info</c> action. Modern portals
/// answer with JSON keyed by channel id; older ones return XMLTV. Stalker timestamps
/// use <c>yyyyMMddHHmmss +ZZZZ</c>; ISO 8601 and date-only values are accepted too.
/// </summary>
public static class StalkerEpgParser
{
    public static IReadOnlyList<Programme> Parse(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return [];
        }

        return body.TrimStart().StartsWith('{') || body.TrimStart().StartsWith('[')
            ? ParseJson(body)
            : ParseXml(body);
    }

    private static IReadOnlyList<Programme> ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var js = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("js", out var node)
            ? node
            : root;

        var programmes = new List<Programme>();
        if (js.ValueKind == JsonValueKind.Object &&
            js.TryGetProperty("data", out var data))
        {
            if (data.ValueKind == JsonValueKind.Array)
            {
                AddItems(data, null, programmes);
                return programmes;
            }

            // Bulk get_epg_info: {"js":{"data":{"45":[...],"46":[...]}}}
            if (data.ValueKind == JsonValueKind.Object)
            {
                foreach (var channel in data.EnumerateObject())
                {
                    if (channel.Value.ValueKind == JsonValueKind.Array)
                    {
                        AddItems(channel.Value, channel.Name, programmes);
                    }
                }

                return programmes;
            }
        }

        if (js.ValueKind == JsonValueKind.Array)
        {
            AddItems(js, null, programmes);
            return programmes;
        }

        if (js.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in js.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Array)
                {
                    AddItems(property.Value, property.Name, programmes);
                }
                else if (property.Value.ValueKind == JsonValueKind.Object &&
                         property.Value.TryGetProperty("data", out var nested) &&
                         nested.ValueKind == JsonValueKind.Array)
                {
                    AddItems(nested, property.Name, programmes);
                }
            }
        }

        return programmes;
    }

    private static void AddItems(
        JsonElement items,
        string? fallbackChannel,
        List<Programme> programmes)
    {
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var channel = Text(item, "ch_id") ?? Text(item, "channel") ?? fallbackChannel;
            var start = UnixSeconds(item, "start_timestamp") ?? ParseStamp(Text(item, "time"));
            var stop = UnixSeconds(item, "stop_timestamp") ?? ParseStamp(Text(item, "time_to"));
            if (string.IsNullOrWhiteSpace(channel) || start is null || stop is null || stop <= start)
            {
                continue;
            }

            programmes.Add(new Programme(
                channel.Trim(),
                start.Value,
                stop.Value,
                Text(item, "name") ?? Text(item, "title") ?? string.Empty,
                Text(item, "descr") ?? Text(item, "description"),
                Text(item, "catchup") ?? Text(item, "catchup_url") ?? Text(item, "url")));
        }
    }

    private static string? Text(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static DateTimeOffset? UnixSeconds(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value))
        {
            return null;
        }

        long number;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when value.TryGetInt64(out number):
                break;
            case JsonValueKind.String when long.TryParse(
                value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number):
                break;
            default:
                return null;
        }

        // Some portals send milliseconds instead of seconds.
        if (Math.Abs(number) > 100_000_000_000)
        {
            number /= 1000;
        }

        return DateTimeOffset.FromUnixTimeSeconds(number);
    }

    private static IReadOnlyList<Programme> ParseXml(string xml)
    {
        var document = XDocument.Parse(xml, LoadOptions.None);
        var programmes = new List<Programme>();
        foreach (var element in document.Descendants("programme"))
        {
            var start = ParseStamp((string?)element.Attribute("start"));
            var stop = ParseStamp((string?)element.Attribute("stop"));
            var channel = ((string?)element.Attribute("channel"))?.Trim();

            if (start is null || stop is null || stop <= start || string.IsNullOrEmpty(channel))
            {
                continue;
            }

            programmes.Add(new Programme(
                channel,
                start.Value,
                stop.Value,
                Text(element, "title") ?? (string?)element.Attribute("title") ?? string.Empty,
                Text(element, "desc"),
                CatchupUrl(element)));
        }

        return programmes;
    }

    private static string? CatchupUrl(XElement element)
    {
        foreach (var name in new[] { "catchup", "catchup-url", "url" })
        {
            var direct = Text(element, name) ?? ((string?)element.Attribute(name))?.Trim();
            if (!string.IsNullOrWhiteSpace(direct))
            {
                return direct;
            }
        }

        var properties = element.Element("properties");
        var nested = properties?.Elements("url")
            .Select(url => (string?)url)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return string.IsNullOrWhiteSpace(nested) ? null : nested.Trim();
    }

    private static string? Text(XElement element, string name) =>
        element.Elements(name).Select(node => node.Value.Trim())
            .FirstOrDefault(value => value.Length > 0);

    public static DateTimeOffset? ParseStamp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        if (DateTimeOffset.TryParseExact(
                text, "yyyyMMddHHmmss zzz", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        // Stalker writes "+0200"; the .NET zzz format requires "+02:00".
        var space = text.LastIndexOf(' ');
        if (space > 0)
        {
            var offset = text[(space + 1)..];
            if (offset.Length == 5 && offset[0] is '+' or '-')
            {
                text = string.Concat(text[..(space + 1)], offset[..3], ":", offset[3..]);
                if (DateTimeOffset.TryParseExact(
                        text, "yyyyMMddHHmmss zzz", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out parsed))
                {
                    return parsed;
                }
            }
        }

        if (DateTimeOffset.TryParse(
                text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out parsed))
        {
            return parsed;
        }

        return DateTime.TryParseExact(
            text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? new DateTimeOffset(date, TimeSpan.Zero)
            : null;
    }
}
