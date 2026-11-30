using System.Text.Json;
using System.Text.Json.Nodes;
using OwnTV.Core.Sports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Sports settings are kept as one JSON blob per profile, matching Core's sports_config_&lt;id&gt;.</summary>
public sealed class FileSportsConfigStore : ISportsConfigStore
{
    private readonly string _root;

    public FileSportsConfigStore(string root)
    {
        _root = Path.Combine(root, "sports", "config");
    }

    public async Task<SportsConfig> LoadAsync(int profileId, CancellationToken ct = default)
    {
        var path = Path.Combine(_root, profileId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".json");
        if (!File.Exists(path))
        {
            return new SportsConfig();
        }

        try
        {
            return SportsConfig.FromJson(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
        }
        catch (IOException)
        {
            return new SportsConfig();
        }
        catch (UnauthorizedAccessException)
        {
            return new SportsConfig();
        }
    }

    public Task SaveAsync(int profileId, SportsConfig config, CancellationToken ct = default) =>
        AtomicWrite.WriteAsync(
            Path.Combine(_root, profileId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".json"),
            config.ToJson(),
            ct);
}

/// <summary>Board, calendar months and alert snapshots in Core's compact JSON shape.</summary>
public sealed class FileSportsCacheStore : ISportsCacheStore
{
    private readonly string _sportsRoot;

    public FileSportsCacheStore(string root)
    {
        _sportsRoot = Path.Combine(root, "sports");
    }

    public async Task<SportsBoard> LoadBoardAsync(CancellationToken ct = default)
    {
        var path = Path.Combine(_sportsRoot, "board.json");
        if (!File.Exists(path))
        {
            return SportsBoard.Empty;
        }

        try
        {
            var node = JsonNode.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
            if (node is not JsonObject root || Number(root, "v") != SportsJson.BoardVersion)
            {
                return SportsBoard.Empty;
            }

            return new SportsBoard(
                Feed(root, "today"),
                Feed(root, "tomorrow"),
                Map(root, "sum", SportsJson.SummaryFrom),
                Map(root, "tab", SportsJson.TableFrom),
                Map(root, "rk", SportsJson.RankingFrom),
                Array.Empty<string>(),
                false,
                Number(root, "at"),
                Items(root, "for").Select(item => item?.GetValue<string>() ?? string.Empty)
                    .Where(key => key.Length > 0).ToArray(),
                root["end"] is JsonObject ends
                    ? ends.ToDictionary(
                        pair => pair.Key,
                        pair => Number(pair.Value, null) ?? 0,
                        StringComparer.Ordinal)
                    : new Dictionary<string, long>(StringComparer.Ordinal));
        }
        catch (JsonException)
        {
            return SportsBoard.Empty;
        }
        catch (IOException)
        {
            return SportsBoard.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return SportsBoard.Empty;
        }
    }

    public Task SaveBoardAsync(SportsBoard board, CancellationToken ct = default)
    {
        var root = new JsonObject
        {
            ["v"] = SportsJson.BoardVersion,
            ["at"] = board.RebuiltAtMs,
            ["for"] = new JsonArray(board.BuiltFor.Select(key => (JsonNode?)JsonValue.Create(key)).ToArray()),
            ["end"] = new JsonObject(board.EndedAt.ToDictionary(
                pair => pair.Key,
                pair => (JsonNode?)JsonValue.Create(pair.Value),
                StringComparer.Ordinal)),
            ["today"] = Feed(board.Today),
            ["tomorrow"] = Feed(board.Tomorrow),
            ["sum"] = new JsonObject(board.Summaries.ToDictionary(
                pair => pair.Key,
                pair => (JsonNode?)SportsJson.Summary(pair.Value),
                StringComparer.Ordinal)),
            ["tab"] = new JsonObject(board.Standings.ToDictionary(
                pair => pair.Key,
                pair => (JsonNode?)SportsJson.Table(pair.Value),
                StringComparer.Ordinal)),
            ["rk"] = new JsonObject(board.Rankings.ToDictionary(
                pair => pair.Key,
                pair => (JsonNode?)SportsJson.Ranking(pair.Value),
                StringComparer.Ordinal)),
        };
        return AtomicWrite.WriteAsync(
            Path.Combine(_sportsRoot, "board.json"),
            root.ToJsonString(),
            ct);
    }

    public async Task<CalendarMonth?> LoadMonthAsync(string leagueKey, DateOnly month, CancellationToken ct = default)
    {
        var path = MonthPath(leagueKey.Replace('/', '_'), month);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var root = JsonNode.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)) as JsonObject;
            if (root is null || Number(root, "v") != SportsJson.CalendarVersion)
            {
                return null;
            }

            var matches = Items(root, "m").Select(SportsJson.MatchFrom)
                .Where(match => match is not null).Select(match => match!).ToArray();
            return new CalendarMonth(month, matches, Number(root, "ss"), true, Number(root, "at"));
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public Task SaveMonthAsync(string leagueKey, CalendarMonth month, CancellationToken ct = default)
    {
        var root = new JsonObject
        {
            ["v"] = SportsJson.CalendarVersion,
            ["at"] = month.SavedAtMs,
            ["ss"] = month.SeasonStartMs,
            ["m"] = new JsonArray(month.Matches.Select(match => (JsonNode?)SportsJson.Match(match)).ToArray()),
        };
        return AtomicWrite.WriteAsync(
            MonthPath(leagueKey.Replace('/', '_'), month.Month),
            root.ToJsonString(),
            ct);
    }

    private string MonthPath(string leagueKey, DateOnly month) => Path.Combine(
        _sportsRoot,
        "calendar",
        leagueKey + "_" + month.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture) + ".json");

    public async Task<Dictionary<string, AlertSnapshot>> LoadAlertsAsync(CancellationToken ct = default)
    {
        var path = Path.Combine(_sportsRoot, "alerts.json");
        if (!File.Exists(path))
        {
            return new Dictionary<string, AlertSnapshot>(StringComparer.Ordinal);
        }

        try
        {
            var root = JsonNode.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)) as JsonObject;
            return root is null
                ? new Dictionary<string, AlertSnapshot>(StringComparer.Ordinal)
                : Map(root, "s", SportsJson.SnapshotFrom);
        }
        catch (JsonException)
        {
            return new Dictionary<string, AlertSnapshot>(StringComparer.Ordinal);
        }
        catch (IOException)
        {
            return new Dictionary<string, AlertSnapshot>(StringComparer.Ordinal);
        }
        catch (UnauthorizedAccessException)
        {
            return new Dictionary<string, AlertSnapshot>(StringComparer.Ordinal);
        }
    }

    public Task SaveAlertsAsync(IReadOnlyDictionary<string, AlertSnapshot> alerts, CancellationToken ct = default)
    {
        var root = new JsonObject
        {
            ["s"] = new JsonObject(alerts.ToDictionary(
                pair => pair.Key,
                pair => (JsonNode?)SportsJson.Snapshot(pair.Value),
                StringComparer.Ordinal)),
            ["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        return AtomicWrite.WriteAsync(Path.Combine(_sportsRoot, "alerts.json"), root.ToJsonString(), ct);
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<Match>> Feed(JsonObject? root, string name)
    {
        if (root?[name] is not JsonObject feeds)
        {
            return new Dictionary<string, IReadOnlyList<Match>>(StringComparer.Ordinal);
        }

        return feeds.ToDictionary(
            pair => pair.Key,
            pair => pair.Value is JsonArray array
                ? (IReadOnlyList<Match>)array.Select(SportsJson.MatchFrom)
                    .Where(match => match is not null).Select(match => match!).ToArray()
                : Array.Empty<Match>(),
            StringComparer.Ordinal);
    }

    private static JsonObject Feed(IReadOnlyDictionary<string, IReadOnlyList<Match>> feeds) => new(
        feeds.ToDictionary(
            pair => pair.Key,
            pair => (JsonNode?)new JsonArray(pair.Value.Select(match => (JsonNode?)SportsJson.Match(match)).ToArray()),
            StringComparer.Ordinal));

    private static Dictionary<string, T> Map<T>(
        JsonObject? root,
        string name,
        Func<JsonNode?, T?> parse) where T : class
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        if (root?[name] is not JsonObject map)
        {
            return result;
        }

        foreach (var (key, value) in map)
        {
            if (parse(value) is { } parsed)
            {
                result[key] = parsed;
            }
        }

        return result;
    }

    private static JsonArray Items(JsonObject? root, string name) =>
        root?[name] is JsonArray array ? array : new JsonArray();

    private static long? Number(JsonNode? node, string? name)
    {
        var value = name is null ? node : node is JsonObject root ? root[name] : null;
        return value is JsonValue scalar && scalar.TryGetValue<long>(out var number) ? number : null;
    }

}

internal static class AtomicWrite
{
    public static async Task WriteAsync(string path, string content, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, content, ct).ConfigureAwait(false);
        File.Move(temporary, path, true);
    }
}
