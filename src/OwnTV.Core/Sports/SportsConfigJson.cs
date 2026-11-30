using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OwnTV.Core.Sports;

/// <summary>
/// The exact compact JSON shape of OwnTV Core's <c>sports_config_&lt;id&gt;</c> blob. Keeping the
/// writer and reader here makes a Windows backup fact readable by Core and vice versa.
/// </summary>
public sealed class SportsConfigJson : JsonConverter<SportsConfig>
{
    public override SportsConfig Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return new SportsConfig();
        }

        var node = JsonNode.Parse(ref reader);
        return node is JsonObject root ? From(root) : new SportsConfig();
    }

    public override void Write(Utf8JsonWriter writer, SportsConfig value, JsonSerializerOptions options)
    {
        To(value).WriteTo(writer);
    }

    private static SportsConfig From(JsonObject root)
    {
        var defaults = new SportsConfig();
        var leagues = Strings(root, "leagues")
            .Where(SportsCatalog.IsKnownKey)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var sportOrder = Strings(root, "sportOrder")
            .Select(name => Enum.TryParse<Sport>(name, true, out var sport) ? sport : (Sport?)null)
            .Where(sport => sport.HasValue)
            .Select(sport => SportPaths.Path(sport!.Value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var teams = Objects(root, "teams")
            .Select(team =>
            {
                var sport = SportPaths.FromPath(Text(team, "s"));
                var id = Text(team, "id");
                if (sport is null || string.IsNullOrWhiteSpace(id))
                {
                    return (FollowedTeam?)null;
                }

                var league = Text(team, "l");
                if (!string.IsNullOrWhiteSpace(league) && SportsCatalog.Find(league)?.Sport != sport)
                {
                    league = null;
                }

                return new FollowedTeam(sport.Value, id, Text(team, "n") ?? string.Empty,
                    Text(team, "ab") ?? string.Empty, league);
            })
            .Where(team => team is not null)
            .Select(team => team!)
            .GroupBy(team => team.Key, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        var languages = Codes(root["languages"] as JsonArray);
        var countries = Codes(root["countries"] as JsonArray) ?? Array.Empty<string>();
        var minQuality = EnumText(root, "minQuality", defaults.MinQuality);
        var autoRebuild = EnumText(root, "autoRebuild", defaults.AutoRebuild);
        var sources = Numbers(root, "sources").Where(id => id > 0).Distinct().ToArray();
        var channels = new Dictionary<string, RememberedChannel>(StringComparer.Ordinal);
        if (root["channels"] is JsonObject channelRoot)
        {
            foreach (var (league, value) in channelRoot)
            {
                var name = Text(value, "n");
                if (SportsCatalog.IsKnownKey(league) && !string.IsNullOrWhiteSpace(name))
                {
                    channels[league] = new RememberedChannel(name!.Trim(), Text(value, "c"));
                }
            }
        }

        var alerts = defaults.Alerts;
        if (root["alerts"] is JsonObject alertRoot)
        {
            var kinds = Strings(alertRoot, "kinds")
                .Select(name => Enum.TryParse<GoalAlertKind>(name, true, out var kind) ? kind : (GoalAlertKind?)null)
                .Where(kind => kind.HasValue)
                .Select(kind => kind!.Value)
                .Distinct()
                .ToArray();
            alerts = new GoalAlerts(
                Bool(alertRoot, "on", false),
                Bool(alertRoot, "closed", false),
                kinds.Length > 0 ? kinds : null,
                Bool(alertRoot, "myTeams", true),
                Bool(alertRoot, "leagues", false),
                Bool(alertRoot, "card", true));
        }

        var playedNode = root["played"] as JsonObject;
        var played = new SportsPlayed(
            Played(playedNode?["t"]),
            Played(playedNode?["l"]));

        var liveRefresh = Int(root, "liveRefreshSeconds", defaults.LiveRefreshSeconds);
        var reminderLead = Int(root, "reminderLead", defaults.ReminderLeadMinutes);
        var calendarRefresh = Int(root, "calendarRefreshDays", defaults.CalendarRefreshDays);

        return new SportsConfig
        {
            Leagues = leagues,
            AllSports = Bool(root, "allSports", false),
            SportOrder = sportOrder,
            AutoRebuild = Enum.IsDefined(autoRebuild) ? autoRebuild : defaults.AutoRebuild,
            Teams = teams,
            Languages = languages,
            Countries = countries,
            MinQuality = Enum.IsDefined(minQuality) ? minQuality : defaults.MinQuality,
            OnlyConfirmed = Bool(root, "onlyConfirmed", false),
            Strict = Bool(root, "strict", true),
            SourceIds = sources,
            RememberFilters = Bool(root, "rememberFilters", false),
            SpoilerFree = Bool(root, "spoilerFree", false),
            ScoreInInfoBar = Bool(root, "scoreInInfoBar", true),
            LiveRefreshSeconds = SportsConfig.LiveRefreshChoices.Contains(liveRefresh)
                ? liveRefresh
                : defaults.LiveRefreshSeconds,
            ShowLikely = Bool(root, "showLikely", true),
            Channels = channels,
            Alerts = alerts,
            ReminderLeadMinutes = SportsConfig.ReminderLeadChoices.Contains(reminderLead)
                ? reminderLead
                : defaults.ReminderLeadMinutes,
            CalendarRefreshDays = SportsConfig.CalendarRefreshChoices.Contains(calendarRefresh)
                ? calendarRefresh
                : defaults.CalendarRefreshDays,
            Played = played,
        };
    }

    private static JsonObject To(SportsConfig config)
    {
        var teams = new JsonArray();
        foreach (var team in config.Teams)
        {
            var node = new JsonObject
            {
                ["s"] = SportPaths.Path(team.Sport),
                ["id"] = team.Id,
                ["n"] = team.Name,
                ["ab"] = team.Abbreviation,
            };
            if (!string.IsNullOrWhiteSpace(team.League))
            {
                node["l"] = team.League;
            }

            teams.Add(node);
        }

        var channels = new JsonObject();
        foreach (var (league, channel) in config.Channels)
        {
            var node = new JsonObject { ["n"] = channel.Name };
            if (!string.IsNullOrWhiteSpace(channel.Country))
            {
                node["c"] = channel.Country;
            }

            channels[league] = node;
        }

        var alerts = new JsonObject
        {
            ["on"] = config.Alerts.Enabled,
            ["closed"] = config.Alerts.WhenClosed,
            ["kinds"] = new JsonArray(config.Alerts.EffectiveKinds
                .Select(kind => (JsonNode?)JsonValue.Create(kind.ToString())).ToArray()),
            ["myTeams"] = config.Alerts.MyTeams,
            ["leagues"] = config.Alerts.FollowedLeagues,
            ["card"] = config.Alerts.LiveCard,
        };

        var played = new JsonObject
        {
            ["t"] = Played(config.Played.Teams),
            ["l"] = Played(config.Played.Leagues),
        };

        var root = new JsonObject
        {
            ["leagues"] = new JsonArray(config.Leagues.Select(key => (JsonNode?)JsonValue.Create(key)).ToArray()),
            ["allSports"] = config.AllSports,
            ["sportOrder"] = new JsonArray(config.SportOrder
                .Select(path => (JsonNode?)JsonValue.Create(SportPaths.FromPath(path)?.ToString() ?? path)).ToArray()),
            ["autoRebuild"] = config.AutoRebuild.ToString(),
            ["teams"] = teams,
            ["languages"] = config.Languages is null
                ? null
                : new JsonArray(config.Languages.Select(code => (JsonNode?)JsonValue.Create(code)).ToArray()),
            ["countries"] = new JsonArray(config.Countries
                .Select(code => (JsonNode?)JsonValue.Create(code)).ToArray()),
            ["minQuality"] = config.MinQuality.ToString(),
            ["onlyConfirmed"] = config.OnlyConfirmed,
            ["strict"] = config.Strict,
            ["sources"] = new JsonArray(config.SourceIds
                .Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
            ["rememberFilters"] = config.RememberFilters,
            ["spoilerFree"] = config.SpoilerFree,
            ["scoreInInfoBar"] = config.ScoreInInfoBar,
            ["liveRefreshSeconds"] = config.LiveRefreshSeconds,
            ["showLikely"] = config.ShowLikely,
            ["channels"] = channels,
            ["alerts"] = alerts,
            ["reminderLead"] = config.ReminderLeadMinutes,
            ["calendarRefreshDays"] = config.CalendarRefreshDays,
            ["played"] = played,
        };
        if (config.Languages is null)
        {
            root.Remove("languages");
        }

        return root;
    }

    private static IReadOnlyList<Played> Played(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return Array.Empty<Played>();
        }

        return root
            .Select(pair =>
            {
                var count = Int(pair.Value, "c", 0);
                var name = Text(pair.Value, "n");
                return count > 0 && !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(pair.Key)
                    ? new Played(name!.Trim(), Text(pair.Value, "ab") ?? string.Empty, count, pair.Key)
                    : (Played?)null;
            })
            .Where(item => item is not null)
            .Select(item => item!)
            .OrderByDescending(item => item.Count)
            .Take(SportsConfig.MaxPlayed)
            .ToArray();
    }

    private static JsonObject Played(IReadOnlyList<Played> items)
    {
        var root = new JsonObject();
        foreach (var item in items.Take(SportsConfig.MaxPlayed))
        {
            root[item.Key ?? item.Name] = new JsonObject
            {
                ["n"] = item.Name,
                ["ab"] = item.Abbreviation,
                ["c"] = item.Count,
            };
        }

        return root;
    }

    private static string[]? Codes(JsonArray? array)
    {
        if (array is null)
        {
            return null;
        }

        return array.Select(ScalarText)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code!.Trim().ToUpperInvariant())
            .Where(code => code.Length == 2 && code.All(char.IsAsciiLetterUpper))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static IEnumerable<string> Strings(JsonObject? node, string name)
    {
        if (node?[name] is not JsonArray array)
        {
            return Array.Empty<string>();
        }

        return array.Select(ScalarText).Where(text => text is not null).Select(text => text!);
    }

    private static IEnumerable<JsonObject> Objects(JsonObject? node, string name) =>
        node?[name] is JsonArray array
            ? array.OfType<JsonObject>()
            : Array.Empty<JsonObject>();

    private static IEnumerable<long> Numbers(JsonObject? node, string name)
    {
        if (node?[name] is not JsonArray array)
        {
            return Array.Empty<long>();
        }

        return array.Select(item => item is JsonValue value && value.TryGetValue<long>(out var number)
                ? (long?)number
                : null)
            .Where(number => number.HasValue)
            .Select(number => number!.Value);
    }

    private static string? Text(JsonNode? node, string name) =>
        node is JsonObject root && root[name] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static string? ScalarText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool Bool(JsonNode? node, string name, bool fallback) =>
        node is JsonObject root && root[name] is JsonValue value && value.TryGetValue<bool>(out var flag)
            ? flag
            : fallback;

    private static int Int(JsonNode? node, string name, int fallback) =>
        node is JsonObject root && root[name] is JsonValue value && value.TryGetValue<int>(out var number)
            ? number
            : fallback;

    private static T EnumText<T>(JsonNode? node, string name, T fallback) where T : struct, Enum =>
        Enum.TryParse(Text(node, name), true, out T parsed) ? parsed : fallback;
}
