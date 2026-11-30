using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OwnTV.Core.Ports;

namespace OwnTV.Backup.Own;

/// <summary>
/// Translates the OwnTV_Core 1.0.72 <c>backup.json</c> (schema v28) to and from the replicated
/// facts used by this client. Core blocks are kept as opaque facts: unknown or future fields survive
/// a Windows round trip byte-for-byte instead of being silently dropped by a partial mapper.
/// </summary>
public static class CoreBackupJson
{
    public const int Version = 28;

    private const string UserPrefix = "core:user:";
    private const string TombstonePrefix = "core:tomb:";
    private const string BlockPrefix = "core:block:";
    private const string EmptyPart = "$empty";
    private const string WindowsFactsBlock = "windowsFacts";
    private const string Device = "core";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// <summary>True for a Core backup, as opposed to the Windows fact-envelope format.</summary>
    public static bool IsCoreShape(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.Number ||
                version.GetInt32() < 21)
            {
                return false;
            }

            return root.TryGetProperty("sections", out var sections) && sections.ValueKind == JsonValueKind.Array ||
                   root.TryGetProperty("profiles", out var profiles) && profiles.ValueKind == JsonValueKind.Array ||
                   root.TryGetProperty("userData", out var userData) && userData.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static BackupPayload FromJson(byte[] body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var version = root.TryGetProperty("version", out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : Version;

        var sections = new Dictionary<BackupSection, List<Fact>>();
        AddRecords(root, "userData", sections, deleted: false);
        AddRecords(root, "tombstones", sections, deleted: true);

        foreach (var property in root.EnumerateObject())
        {
            if (property.Name is "version" or "sections" or "userData" or "tombstones")
            {
                continue;
            }

            if (property.Name == WindowsFactsBlock && property.Value.ValueKind == JsonValueKind.Array)
            {
                AddWindowsFacts(sections, property.Value);
                continue;
            }

            var section = SectionForBlock(property.Name);
            AddBlock(sections, section, property.Name, property.Value);
        }

        return new BackupPayload(
            version,
            sections.ToDictionary(
                pair => pair.Key,
                pair => new SectionData(pair.Key, pair.Value),
                EqualityComparer<BackupSection>.Default),
            new Dictionary<string, byte[]>(StringComparer.Ordinal));
    }

    public static byte[] ToJson(BackupPayload payload)
    {
        var root = new JsonObject { ["version"] = Version };
        var sections = new JsonArray();
        foreach (var section in payload.Sections.Keys.OrderBy(SectionName, StringComparer.Ordinal))
        {
            sections.Add(SectionName(section));
        }

        root["sections"] = sections;

        var userData = new List<JsonNode?>();
        var tombstones = new List<JsonNode?>();
        var windowsFacts = new JsonArray();
        var arrays = new Dictionary<string, SortedDictionary<int, JsonNode?>>(StringComparer.Ordinal);
        var objects = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var scalars = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);

        foreach (var (section, data) in payload.Sections)
        {
            foreach (var fact in data.Facts)
            {
                var node = Parse(fact.Json);
                if (fact.EntityKey.StartsWith(UserPrefix, StringComparison.Ordinal) ||
                    fact.EntityKey.StartsWith(TombstonePrefix, StringComparison.Ordinal))
                {
                    var target = fact.EntityKey.StartsWith(TombstonePrefix, StringComparison.Ordinal)
                        ? tombstones
                        : userData;
                    target.Add(node?.DeepClone());
                    continue;
                }

                if (!fact.EntityKey.StartsWith(BlockPrefix, StringComparison.Ordinal))
                {
                    windowsFacts.Add(new JsonObject
                    {
                        ["section"] = SectionName(section),
                        ["key"] = fact.EntityKey,
                        ["json"] = node?.DeepClone(),
                        ["ms"] = fact.UpdatedAtUtcMs,
                        ["device"] = fact.DeviceId,
                        ["deleted"] = fact.Deleted
                    });
                    continue;
                }

                var suffix = fact.EntityKey[BlockPrefix.Length..];
                var separator = suffix.IndexOf(':');
                var name = separator < 0 ? suffix : suffix[..separator];
                var part = separator < 0 ? string.Empty : suffix[(separator + 1)..];
                if (part == EmptyPart)
                {
                    scalars[name] = node?.DeepClone();
                    continue;
                }

                if (int.TryParse(part, out var index))
                {
                    if (!arrays.TryGetValue(name, out var list))
                    {
                        arrays[name] = list = [];
                    }

                    list[index] = node?.DeepClone();
                }
                else if (part.Length == 0)
                {
                    scalars[name] = node?.DeepClone();
                }
                else
                {
                    if (!objects.TryGetValue(name, out var item))
                    {
                        objects[name] = item = [];
                    }

                    item[part] = node?.DeepClone();
                }
            }
        }

        if (userData.Count > 0)
        {
            root["userData"] = new JsonArray(userData.ToArray());
        }

        if (tombstones.Count > 0)
        {
            root["tombstones"] = new JsonArray(tombstones.ToArray());
        }

        foreach (var (name, list) in arrays.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            root[name] = new JsonArray(list.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray());
        }

        foreach (var (name, item) in objects.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            root[name] = item;
        }

        foreach (var (name, value) in scalars.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            root[name] = value?.DeepClone();
        }

        if (windowsFacts.Count > 0)
        {
            root[WindowsFactsBlock] = windowsFacts;
        }

        return Encoding.UTF8.GetBytes(root.ToJsonString(Json));
    }

    private static void AddRecords(
        JsonElement root,
        string name,
        Dictionary<BackupSection, List<Fact>> sections,
        bool deleted)
    {
        if (!root.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var record in array.EnumerateArray())
        {
            if (record.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var kind = record.TryGetProperty("kind", out var value) ? value.GetString() ?? string.Empty : string.Empty;
            var section = SectionForKind(kind);
            var stamp = record.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.Number
                ? at.GetInt64()
                : 0L;
            var fact = new Fact(
                (deleted ? TombstonePrefix : UserPrefix) + kind + ":" + Identity(record),
                record.GetRawText(),
                stamp,
                Device,
                deleted);

            Add(sections, section, fact);
        }
    }

    private static void AddWindowsFacts(
        Dictionary<BackupSection, List<Fact>> sections,
        JsonElement array)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("key", out var key) ||
                key.ValueKind != JsonValueKind.String ||
                !TryParseSection(item.TryGetProperty("section", out var sectionName) ? sectionName.GetString() : null, out var section))
            {
                continue;
            }

            Add(sections, section, new Fact(
                key.GetString()!,
                item.TryGetProperty("json", out var json) ? json.GetRawText() : "{}",
                item.TryGetProperty("ms", out var ms) && ms.ValueKind == JsonValueKind.Number ? ms.GetInt64() : 0L,
                item.TryGetProperty("device", out var device) ? device.GetString() ?? Device : Device,
                item.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True));
        }
    }

    private static bool TryParseSection(string? name, out BackupSection section)
    {
        switch (name?.ToUpperInvariant())
        {
            case "SOURCES":
            case "PLAYLISTS":
                section = BackupSection.Playlists;
                return true;
            case "MANUAL_REORDER":
            case "MANUALREORDER":
                section = BackupSection.ManualReorder;
                return true;
            default:
                return Enum.TryParse(name, ignoreCase: true, out section);
        }
    }

    private static void AddBlock(
        Dictionary<BackupSection, List<Fact>> sections,
        BackupSection section,
        string name,
        JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                Add(sections, section, BlockFact(name, index.ToString("D5"), item));
                index++;
            }

            if (index == 0)
            {
                Add(sections, section, BlockFact(name, EmptyPart, value));
            }

            return;
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            var count = 0;
            foreach (var property in value.EnumerateObject())
            {
                Add(sections, section, BlockFact(name, property.Name, property.Value));
                count++;
            }

            if (count == 0)
            {
                Add(sections, section, BlockFact(name, EmptyPart, value));
            }

            return;
        }

        Add(sections, section, BlockFact(name, string.Empty, value));
    }

    private static Fact BlockFact(string name, string part, JsonElement value) =>
        new(BlockPrefix + name + (part.Length == 0 ? string.Empty : ":" + part), value.GetRawText(), 0, Device, false);

    private static void Add(Dictionary<BackupSection, List<Fact>> sections, BackupSection section, Fact fact)
    {
        if (!sections.TryGetValue(section, out var facts))
        {
            sections[section] = facts = [];
        }

        facts.Add(fact);
    }

    /// <summary>Stable identity of a Core user-data record, excluding its mutable payload.</summary>
    private static string Identity(JsonElement record)
    {
        var parts = new List<string>();
        foreach (var name in new[] { "p", "t", "src", "rid", "oid", "name", "ctx", "k", "tp" })
        {
            if (!record.TryGetProperty(name, out var value))
            {
                continue;
            }

            parts.Add(name + "=" + value.GetRawText());
        }

        return parts.Count == 0
            ? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(record.GetRawText())))[..16]
            : string.Join("|", parts);
    }

    private static BackupSection SectionForKind(string kind) => kind switch
    {
        "fav" => BackupSection.Favorites,
        "his" => BackupSection.History,
        "prog" => BackupSection.Resume,
        "order" or "sort" or "member" => BackupSection.ManualReorder,
        _ => BackupSection.Settings
    };

    private static BackupSection SectionForBlock(string name) => name switch
    {
        "sources" or "links" or "epgSources" or "playlistAutoRefresh" or "epgAutoRefresh" or
            "epgUseLogos" or "defaultSourceId" => BackupSection.Playlists,
        "customizations" or "homeConfigs" or "hideNewCategories" or "tmdbOverrides" => BackupSection.Customize,
        _ => BackupSection.Settings
    };

    private static string SectionName(BackupSection section) => section switch
    {
        BackupSection.Playlists => "SOURCES",
        BackupSection.ManualReorder => "MANUAL_REORDER",
        _ => section.ToString().ToUpperInvariant()
    };

    private static JsonNode? Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return JsonValue.Create(json);
        }
    }
}
