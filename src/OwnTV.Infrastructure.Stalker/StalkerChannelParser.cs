using System.Text.Json;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker;

public static class StalkerChannelParser
{
    public static IReadOnlyList<StalkerChannel> Parse(
        string json,
        IReadOnlyDictionary<string, string>? channelMap = null)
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

            channels.Add(new StalkerChannel(
                id,
                epgKey,
                name.Trim(),
                String(item, "genres_str") is { Length: > 0 } genre ? genre : null,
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
}
