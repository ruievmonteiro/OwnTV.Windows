using System.Globalization;
using System.Xml.Linq;
using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>
/// Parses the XMLTV document returned by Stalker's <c>get_epg_info</c> action.
/// Stalker timestamps use <c>yyyyMMddHHmmss +ZZZZ</c>; ISO 8601 and date-only
/// values are accepted as well. Catch-up URLs may appear in several vendor variants.
/// </summary>
public static class StalkerEpgParser
{
    public static IReadOnlyList<Programme> Parse(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return [];
        }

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
