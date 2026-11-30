using System.Globalization;
using System.Text.Json.Nodes;
using OwnTV.Core.Sports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Compact file format shared with OwnTV Core's <c>sports/board.json</c> (version 3) and
/// <c>sports/calendar/*.json</c> (version 1). Unknown or malformed entries are skipped.
/// </summary>
internal static class SportsJson
{
    public const int BoardVersion = 3;
    public const int CalendarVersion = 1;

    public static JsonObject Match(Match match)
    {
        var node = new JsonObject
        {
            ["id"] = match.Id,
            ["sp"] = match.Sport.ToString(),
            ["f"] = match.LeagueKey,
            ["ls"] = match.LeagueSlug,
            ["ln"] = match.LeagueName,
            ["t0"] = match.StartMs,
            ["st"] = match.State.ToString(),
            ["tx"] = match.StatusText,
            ["ti"] = match.Title,
            ["c"] = new JsonArray(match.Competitors.Select(Competitor).ToArray<JsonNode?>()),
            ["b"] = new JsonArray((match.Broadcasts ?? Array.Empty<Broadcast>())
                .Select(broadcast => (JsonNode)Broadcast(broadcast)).ToArray()),
            ["e"] = new JsonArray((match.Events ?? Array.Empty<MatchEvent>())
                .Select(Event).ToArray<JsonNode?>()),
        };
        Put(node, "sub", match.Subtitle);
        Put(node, "ve", match.Venue);
        if (match.Clock is { } clock)
        {
            var period = int.TryParse(clock.Period, NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var parsed)
                ? parsed
                : 0;
            var value = new JsonObject
            {
                ["d"] = clock.Display,
                ["p"] = period,
            };
            Put(value, "ov", clock.Overs);
            if (clock.HalfTime)
            {
                value["ht"] = true;
            }

            node["ck"] = value;
        }

        return node;
    }

    private static JsonObject Broadcast(Broadcast broadcast)
    {
        var node = new JsonObject { ["n"] = broadcast.Name };
        Put(node, "m", broadcast.Market);
        return node;
    }

    private static JsonNode Competitor(Competitor competitor)
    {
        var node = new JsonObject
        {
            ["tm"] = Team(competitor.Team),
            ["h"] = competitor.Home,
        };
        if (competitor.Winner.HasValue)
        {
            node["w"] = competitor.Winner.Value;
        }

        if (competitor.Score is { } score)
        {
            var periods = new JsonArray();
            foreach (var period in score.Periods ?? Array.Empty<PeriodScore>())
            {
                var value = new JsonObject { ["v"] = period.Value };
                if (period.Tiebreak.HasValue)
                {
                    value["tb"] = period.Tiebreak.Value;
                }

                periods.Add(value);
            }

            var scoreNode = new JsonObject
            {
                ["t"] = score.Text,
                ["p"] = periods,
            };
            if (score.Value.HasValue)
            {
                scoreNode["v"] = score.Value.Value;
            }

            node["s"] = scoreNode;
        }

        return node;
    }

    private static JsonNode Team(Team team)
    {
        var node = new JsonObject
        {
            ["id"] = team.Id,
            ["n"] = team.Name,
            ["sn"] = string.IsNullOrWhiteSpace(team.ShortName) ? team.Name : team.ShortName,
            ["ab"] = team.Abbreviation,
            ["at"] = team.IsAthlete,
        };
        Put(node, "lo", team.Location);
        Put(node, "img", team.LogoUrl);
        Put(node, "co", team.Country);
        return node;
    }

    private static JsonNode Event(MatchEvent matchEvent)
    {
        var node = new JsonObject
        {
            ["k"] = matchEvent.Kind.ToString(),
            ["p"] = new JsonArray((matchEvent.Players ?? Array.Empty<string>())
                .Select(player => (JsonNode)JsonValue.Create(player)).ToArray()),
        };
        Put(node, "m", matchEvent.Minute);
        Put(node, "tm", matchEvent.TeamId);
        Put(node, "tx", matchEvent.Text);
        return node;
    }

    public static Match? MatchFrom(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return null;
        }

        var sport = EnumValue(root, "sp", Sport.SOCCER);
        var state = EnumValue(root, "st", MatchState.PRE);
        var competitors = Values(root, "c")
            .Select(CompetitorFrom)
            .Where(item => item is not null)
            .Select(item => item!)
            .ToArray();
        var clock = root["ck"] as JsonObject;
        var period = Number(clock, "p");
        return new Match(
            Text(root, "id") ?? string.Empty,
            sport,
            Text(root, "ls") ?? string.Empty,
            Text(root, "ln") ?? string.Empty,
            Number(root, "t0") ?? 0,
            state,
            Text(root, "tx") ?? string.Empty,
            competitors,
            clock is null
                ? null
                : new MatchClock(
                    Text(clock, "d") ?? string.Empty,
                    period?.ToString(CultureInfo.InvariantCulture),
                    Text(clock, "ov"),
                    Bool(clock, "ht")),
            Values(root, "b").Select(item => new Broadcast(
                Text(item, "n") ?? string.Empty,
                Text(item, "m"))).ToArray(),
            Values(root, "e").Select(EventFrom).Where(item => item is not null).Select(item => item!).ToArray(),
            Feed: Text(root, "f"),
            Title: Text(root, "ti") ?? string.Empty,
            Subtitle: Text(root, "sub"),
            Venue: Text(root, "ve"));
    }

    private static Competitor? CompetitorFrom(JsonNode? node)
    {
        if (node is not JsonObject root || root["tm"] is not JsonObject teamNode)
        {
            return null;
        }

        var scoreNode = root["s"] as JsonObject;
        var score = scoreNode is null
            ? null
            : new Score(
                Text(scoreNode, "t") ?? string.Empty,
                (int?)Number(scoreNode, "v"),
                Values(scoreNode, "p").Select(period => new PeriodScore(
                    (int)(Number(period, "v") ?? 0),
                    (int?)Number(period, "tb"))).ToArray());
        return new Competitor(
            TeamFrom(teamNode),
            Bool(root, "h"),
            root["w"] is JsonValue winner && winner.TryGetValue<bool>(out var won) ? won : null,
            score);
    }

    private static Team TeamFromNode(JsonNode? node) =>
        node is JsonObject root && root["tm"] is JsonObject team
            ? TeamFrom(team)
            : new Team(string.Empty, string.Empty);

    private static Team TeamFrom(JsonObject node) => new(
        Text(node, "id") ?? string.Empty,
        Text(node, "n") ?? string.Empty,
        Text(node, "sn") ?? string.Empty,
        Text(node, "ab") ?? string.Empty,
        Text(node, "lo"),
        Text(node, "img"),
        Bool(node, "at"),
        Text(node, "co"));

    private static MatchEvent? EventFrom(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return null;
        }

        var kind = EnumValue<MatchEventKind>(root, "k", (MatchEventKind)(-1));
        if (!Enum.IsDefined(kind))
        {
            return null;
        }

        return new MatchEvent(
            kind,
            Text(root, "m"),
            Text(root, "tm"),
            Values(root, "p").Select(player => ScalarText(player) ?? string.Empty).ToArray(),
            Text(root, "tx"));
    }

    public static JsonNode Summary(MatchSummary summary)
    {
        static JsonObject Stat(StatLine line)
        {
            var node = new JsonObject
            {
                ["n"] = line.Name,
                ["l"] = line.Label,
            };
            Put(node, "h", line.Home);
            Put(node, "a", line.Away);
            return node;
        }

        static JsonObject Lineup(Lineup lineup)
        {
            var node = new JsonObject
            {
                ["tm"] = lineup.TeamId,
                ["s"] = new JsonArray((lineup.Starters ?? Array.Empty<LineupPlayer>())
                    .Select(Player).ToArray<JsonNode?>()),
                ["b"] = new JsonArray((lineup.Bench ?? Array.Empty<LineupPlayer>())
                    .Select(Player).ToArray<JsonNode?>()),
            };
            Put(node, "f", lineup.Formation);
            return node;
        }

        var form = new JsonObject();
        foreach (var (teamId, games) in summary.Form ?? new Dictionary<string, IReadOnlyList<FormGame>>())
        {
            form[teamId] = new JsonArray(games.Select(game => (JsonNode)new JsonObject
            {
                ["t"] = game.StartMs,
                ["r"] = game.Result,
                ["o"] = game.Opponent,
                ["h"] = game.Home,
                ["s"] = game.Score,
            }).ToArray());
        }

        return new JsonObject
        {
            ["m"] = Match(summary.Match),
            ["tl"] = new JsonArray(summary.Timeline.Select(Event).ToArray<JsonNode?>()),
            ["st"] = new JsonArray(summary.Stats.Select(Stat).ToArray<JsonNode?>()),
            ["lu"] = new JsonArray(summary.Lineups.Select(Lineup).ToArray<JsonNode?>()),
            ["fo"] = form,
        };
    }

    private static JsonNode Player(LineupPlayer player)
    {
        var node = new JsonObject { ["n"] = player.Name };
        Put(node, "j", player.Jersey);
        Put(node, "p", player.Position);
        if (player.SubbedIn)
        {
            node["in"] = true;
        }

        if (player.SubbedOut)
        {
            node["out"] = true;
        }

        return node;
    }

    public static MatchSummary? SummaryFrom(JsonNode? node)
    {
        if (node is not JsonObject root || MatchFrom(root["m"]) is not { } match)
        {
            return null;
        }

        var stats = Values(root, "st").Select(item => new StatLine(
            Text(item, "n") ?? string.Empty,
            Text(item, "l") ?? string.Empty,
            Text(item, "h"),
            Text(item, "a"))).ToArray();
        var lineups = Values(root, "lu").Select(item => new Lineup(
            Text(item, "tm") ?? string.Empty,
            Text(item, "f"),
            Values(item, "s").Select(PlayerFrom).ToArray(),
            Values(item, "b").Select(PlayerFrom).ToArray())).ToArray();
        var form = new Dictionary<string, IReadOnlyList<FormGame>>(StringComparer.Ordinal);
        if (root["fo"] is JsonObject formNode)
        {
            foreach (var (teamId, value) in formNode)
            {
                if (value is null)
                {
                    continue;
                }

                form[teamId] = value.AsArray().Select(item => new FormGame(
                    Number(item, "t") ?? 0,
                    Text(item, "r") ?? string.Empty,
                    Text(item, "o") ?? string.Empty,
                    Bool(item, "h"),
                    Text(item, "s") ?? string.Empty)).ToArray();
            }
        }

        return new MatchSummary(
            match,
            Values(root, "tl").Select(EventFrom).Where(item => item is not null).Select(item => item!).ToArray(),
            stats,
            lineups,
            form);
    }

    private static LineupPlayer PlayerFrom(JsonNode? node) => new(
        Text(node, "n") ?? string.Empty,
        Text(node, "j"),
        Text(node, "p"),
        Bool(node, "in"),
        Bool(node, "out"));

    public static JsonNode Table(StandingsTable table)
    {
        static JsonObject Row(StandingsRow row)
        {
            var node = new JsonObject
            {
                ["rk"] = row.Rank,
                ["tm"] = Team(row.Team),
                ["p"] = row.Played,
                ["w"] = row.Won,
                ["d"] = row.Drawn,
                ["l"] = row.Lost,
                ["f"] = row.Scored,
                ["a"] = row.Conceded,
                ["gd"] = row.Difference,
                ["pt"] = row.Points,
                ["ot"] = row.OtLosses,
                ["pc"] = row.WinPercent,
                ["gb"] = row.GamesBehind,
            };
            Put(node, "no", row.Note);
            return node;
        }

        return new JsonObject
        {
            ["k"] = table.LeagueKey,
            ["g"] = new JsonArray(table.Groups.Select(group => (JsonNode)new JsonObject
            {
                ["n"] = group.Name,
                ["r"] = new JsonArray(group.Rows.Select(Row).ToArray<JsonNode?>()),
            }).ToArray()),
        };
    }

    public static StandingsTable? TableFrom(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return null;
        }

        var groups = Values(root, "g").Select(group => new StandingsGroup(
            Text(group, "n") ?? string.Empty,
            Values(group, "r").Select(item => new StandingsRow(
                (int)(Number(item, "rk") ?? 0),
                TeamFromNode(item),
                (int)(Number(item, "p") ?? 0),
                (int)(Number(item, "w") ?? 0),
                (int)(Number(item, "d") ?? 0),
                (int)(Number(item, "l") ?? 0),
                (int)(Number(item, "f") ?? 0),
                (int)(Number(item, "a") ?? 0),
                (int)(Number(item, "gd") ?? 0),
                (int)(Number(item, "pt") ?? 0),
                Text(item, "no"),
                (int)(Number(item, "ot") ?? 0),
                Text(item, "pc") ?? string.Empty,
                Text(item, "gb") ?? string.Empty)).ToArray())).ToArray();
        return groups.Length == 0 ? null : new StandingsTable(Text(root, "k") ?? string.Empty, groups);
    }

    public static JsonNode Ranking(Ranking ranking) => new JsonObject
    {
        ["k"] = ranking.LeagueKey,
        ["g"] = new JsonArray(ranking.Groups.Select(group => (JsonNode)new JsonObject
        {
            ["n"] = group.Name,
            ["r"] = new JsonArray(group.Rows.Select(row => (JsonNode)new JsonObject
            {
                ["rk"] = row.Rank,
                ["tm"] = Team(row.Team),
                ["pt"] = row.Points,
            }).ToArray()),
        }).ToArray()),
    };

    public static Ranking? RankingFrom(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return null;
        }

        var groups = Values(root, "g").Select(group => new RankingGroup(
            Text(group, "n") ?? string.Empty,
            Values(group, "r").Select(item => new RankingRow(
                (int)(Number(item, "rk") ?? 0),
                TeamFromNode(item),
                (int)(Number(item, "pt") ?? 0))).ToArray())).ToArray();
        return groups.Length == 0 ? null : new Ranking(Text(root, "k") ?? string.Empty, groups);
    }

    public static JsonObject Snapshot(AlertSnapshot snapshot) => new()
    {
        ["s"] = snapshot.State,
        ["h"] = snapshot.Home,
        ["a"] = snapshot.Away,
        ["hw"] = snapshot.HomeWickets,
        ["aw"] = snapshot.AwayWickets,
        ["r"] = snapshot.RedCards,
        ["ht"] = snapshot.HalfTime,
    };

    public static AlertSnapshot? SnapshotFrom(JsonNode? node) => node is not JsonObject root
        ? null
        : new AlertSnapshot(
            Text(root, "s") ?? "PRE",
            Text(root, "h"),
            Text(root, "a"),
            (int)(Number(root, "hw") ?? 0),
            (int)(Number(root, "aw") ?? 0),
            (int)(Number(root, "r") ?? 0),
            Bool(root, "ht"));

    private static IEnumerable<JsonNode?> Values(JsonObject? root, string name)
    {
        if (root is null || root[name] is not JsonArray array)
        {
            return Array.Empty<JsonNode?>();
        }

        return array.ToArray();
    }

    private static IEnumerable<JsonNode?> Values(JsonNode? node, string name) =>
        node is JsonObject root ? Values(root, name) : Array.Empty<JsonNode?>();

    private static JsonObject? Object(JsonNode? node, string name) =>
        node is JsonObject root && root[name] is JsonObject value ? value : null;

    private static string? ScalarText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static void Put(JsonObject node, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            node[name] = value;
        }
    }

    private static string? Text(JsonNode? node, string name) =>
        node is JsonObject root && root[name] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static T EnumValue<T>(JsonObject? root, string name, T fallback) where T : struct, Enum
    {
        var text = Text(root, name);
        if (!string.IsNullOrEmpty(text) && Enum.TryParse(text, true, out T parsed))
        {
            return parsed;
        }

        var number = Number(root, name);
        if (number is long value && value is >= int.MinValue and <= int.MaxValue &&
            Enum.IsDefined(typeof(T), (int)value))
        {
            return (T)Enum.ToObject(typeof(T), (int)value);
        }

        return fallback;
    }

    private static long? Number(JsonNode? node, string name)
    {
        if (node is not JsonObject root || root[name] is not JsonValue value)
        {
            return null;
        }

        return value.TryGetValue<long>(out var number)
            ? number
            : long.TryParse(value.GetValue<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
                ? number
                : null;
    }

    private static bool Bool(JsonNode? node, string name) =>
        node is JsonObject root && root[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}
