using System.Globalization;
using System.Net.Http.Headers;
using System.Xml;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>Streaming XMLTV reader for standalone EPG feeds. Channel ids are stored lowercased, as the guide reads them.</summary>
public sealed class XmltvEpgSource(HttpClient http) : IXmltvEpgSource
{
    public async Task<EpgBatch> FetchAsync(
        long sourceId,
        string url,
        string? userAgent,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(userAgent)) request.Headers.UserAgent.ParseAdd(userAgent);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        var fetched = DateTimeOffset.UtcNow;
        var programmes = new List<Programme>();
        var dedupe = new FeedDedupe();
        var settings = new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreWhitespace = true,
        };
        using var reader = XmlReader.Create(stream, settings);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            if (reader.NodeType != XmlNodeType.Element ||
                !string.Equals(reader.LocalName, "programme", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var channel = (reader.GetAttribute("channel") ?? string.Empty).Trim().ToLowerInvariant();
            var start = ParseStamp(reader.GetAttribute("start"));
            var stop = ParseStamp(reader.GetAttribute("stop"));
            if (channel.Length == 0 || start is null || stop is null || stop <= start) continue;

            string? title = null;
            string? description = null;
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                if (reader.NodeType == XmlNodeType.EndElement &&
                    string.Equals(reader.LocalName, "programme", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                if (reader.NodeType != XmlNodeType.Element) continue;
                var name = reader.LocalName.ToLowerInvariant();
                if (name is "title" or "desc")
                {
                    var value = (await reader.ReadElementContentAsStringAsync().ConfigureAwait(false)).Trim();
                    if (name == "title") title = value;
                    else description = value;
                }
            }
            if (string.IsNullOrWhiteSpace(title)) continue;
            if (!dedupe.Accept(channel, start.Value.ToUnixTimeMilliseconds(), stop.Value.ToUnixTimeMilliseconds(), title)) continue;
            programmes.Add(new Programme(channel, start.Value, stop.Value, title, description, null, sourceId));
        }

        return new EpgBatch(programmes, fetched);
    }

    internal static DateTimeOffset? ParseStamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Trim();
        if (value.Length >= 14 && int.TryParse(value.AsSpan(0, 14), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            var date = value[..14];
            var zone = value.Length > 15 ? value[14..].Replace(" ", string.Empty) : "+0000";
            if (DateTimeOffset.TryParseExact(
                    date + zone,
                    "yyyyMMddHHmmsszzz",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var parsed))
            {
                return parsed.ToUniversalTime();
            }
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var fallback)
            ? fallback.ToUniversalTime()
            : null;
    }
}
