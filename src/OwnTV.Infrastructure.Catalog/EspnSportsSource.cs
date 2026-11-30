using System.Globalization;
using System.Net;
using System.Text.Json;
using OwnTV.Core.Sports;
using RegexMatch = System.Text.RegularExpressions.Regex;

namespace OwnTV.Infrastructure.Catalog;

internal sealed class SportsHttpException : Exception
{
    public SportsHttpException(int code) : base("HTTP " + code.ToString(CultureInfo.InvariantCulture)) => Code = code;

    public int Code { get; }
}

internal sealed class SportsPausedException : Exception
{
    public SportsPausedException() : base("paused")
    {
    }
}

/// <summary>
/// Direct, read-only access to ESPN's public scoreboard endpoints. No key, account, WorkerOwnTV
/// proxy or second service is used; the shared proxy/DNS HttpClient is supplied by the app.
/// </summary>
public sealed class EspnSportsSource : ISportsSource
{
    private const string Site = "https://site.api.espn.com";
    private const string Web = "https://site.web.api.espn.com";
    private const int MonthLimit = 1000;
    private HttpClient _http;
    private readonly SemaphoreSlim _gate = new(4, 4);
    private long _pausedUntilMs;

    public EspnSportsSource(HttpClient http)
    {
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(10);
    }

    /// <summary>Rebinds to the proxy/DNS-aware client after network settings change.</summary>
    public void UseClient(HttpClient http)
    {
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(10);
    }

    public Task<IReadOnlyList<Match>> ScoreboardAsync(League league, DateOnly day, CancellationToken ct = default)
    {
        if (league.Sport == Sport.CRICKET)
        {
            var headerUrl = $"{Web}/apis/v2/scoreboard/header?sport=cricket&dates={day:yyyyMMdd}";
            return RunAsync(async token => ParseCricketHeader(await GetAsync(headerUrl, token).ConfigureAwait(false)), ct);
        }

        var url = $"{Site}/apis/site/v2/sports/{SportPaths.Path(league.Sport)}/{Esc(league.Slug)}/scoreboard" +
            $"?dates={day:yyyyMMdd}" +
            (league.Group.HasValue ? $"&groups={league.Group.Value.ToString(CultureInfo.InvariantCulture)}" : string.Empty) +
            $"&limit={MonthLimit}";
        return RunAsync(async token => ParseScoreboard(await GetAsync(url, token).ConfigureAwait(false), league), ct);
    }

    public Task<IReadOnlyList<Match>> MonthAsync(League league, DateOnly month, CancellationToken ct = default)
    {
        if (league.Sport == Sport.CRICKET)
        {
            return Task.FromResult<IReadOnlyList<Match>>(Array.Empty<Match>());
        }

        var url = $"{Site}/apis/site/v2/sports/{SportPaths.Path(league.Sport)}/{Esc(league.Slug)}/scoreboard" +
            $"?dates={month:yyyyMM}&limit={MonthLimit}";
        return RunAsync(async token => ParseScoreboard(await GetAsync(url, token).ConfigureAwait(false), league), ct);
    }

    public Task<MatchSummary?> SummaryAsync(Match match, CancellationToken ct = default)
    {
        var url = $"{Site}/apis/site/v2/sports/{SportPaths.Path(match.Sport)}/{Esc(match.LeagueSlug)}/summary" +
            $"?event={Esc(match.Id)}";
        return RunAsync(async token =>
        {
            var json = await GetAsync(url, token).ConfigureAwait(false);
            return ParseSummary(match, json);
        }, ct);
    }

    public Task<StandingsTable?> StandingsAsync(League league, CancellationToken ct = default)
    {
        var url = league.Sport == Sport.RACING
            ? $"{Site}/apis/v2/sports/racing/{Esc(league.Slug)}/standings"
            : $"{Site}/apis/v2/sports/{SportPaths.Path(league.Sport)}/{Esc(league.Slug)}/standings";
        return RunAsync(async token => ParseStandings(league, await GetAsync(url, token).ConfigureAwait(false)), ct);
    }

    public Task<Ranking?> RankingsAsync(League league, CancellationToken ct = default)
    {
        var url = league.Sport == Sport.TENNIS
            ? $"{Site}/apis/site/v2/sports/tennis/{Esc(league.Slug)}/rankings"
            : $"{Site}/apis/v2/sports/racing/{Esc(league.Slug)}/standings";
        return RunAsync(async token =>
        {
            var json = await GetAsync(url, token).ConfigureAwait(false);
            return league.Sport == Sport.TENNIS
                ? ParseTennisRanking(league, json)
                : ParseRacingRanking(league, json);
        }, ct);
    }

    public Task<IReadOnlyList<Team>> TeamsAsync(League league, CancellationToken ct = default)
    {
        var url = $"{Site}/apis/site/v2/sports/{SportPaths.Path(league.Sport)}/{Esc(league.Slug)}/teams" +
            $"?limit={MonthLimit}";
        return RunAsync(async token => ParseTeams(await GetAsync(url, token).ConfigureAwait(false)), ct);
    }

    private async Task<string> GetAsync(string url, CancellationToken ct)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new SportsHttpException((int)response.StatusCode);
        }

        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        if (Interlocked.Read(ref _pausedUntilMs) > NowMs)
        {
            throw new SportsPausedException();
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Interlocked.Read(ref _pausedUntilMs) > NowMs)
            {
                throw new SportsPausedException();
            }

            try
            {
                return await work(ct).ConfigureAwait(false);
            }
            catch (SportsHttpException ex)
            {
                var pause = SportsRules.PauseAfter(ex.Code);
                if (pause.HasValue)
                {
                    Interlocked.Exchange(ref _pausedUntilMs, pause.Value);
                }

                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static IReadOnlyList<Match> ParseScoreboard(string json, League? league = null)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var leagueElement = Prop(root, "leagues");
        var leagueName = Str(Prop(
            leagueElement.ValueKind == JsonValueKind.Array && leagueElement.GetArrayLength() > 0
                ? leagueElement[0]
                : default,
            "name")) ?? league?.Name ?? "Event";
        var result = new List<Match>();
        if (!TryProp(root, "events", out var events) || events.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var element in events.EnumerateArray())
        {
            try
            {
                result.AddRange(ParseEvent(element, leagueName, league?.Key));
            }
            catch (JsonException)
            {
                // A malformed event must never hide the rest of the scoreboard.
            }
            catch (InvalidOperationException)
            {
                // Same rule for missing required properties.
            }
        }

        return result;
    }

    private static IEnumerable<Match> ParseEvent(JsonElement element, string leagueName, string? leagueKey)
    {
        var id = Str(Prop(element, "id")) ?? string.Empty;
        var sport = SportPaths.FromPath(Str(Prop(Prop(element, "sport"), "slug"))) ??
            SportPaths.FromPath(Str(Prop(Prop(element, "league"), "slug"))) ?? Sport.SOCCER;
        var leagueSlug = Str(Prop(Prop(element, "league"), "slug")) ??
            Str(Prop(Prop(element, "league"), "name")) ?? "all";
        var feed = leagueKey ?? SportPaths.Path(sport) + "/" + leagueSlug;
        var start = Date(Prop(element, "date"));
        var status = Prop(element, "status");
        var type = Prop(status, "type");
        var state = State(type);
        var statusText = Str(Prop(type, "shortDetail")) ?? Str(Prop(type, "description")) ?? string.Empty;
        var clock = new MatchClock(
            Str(Prop(type, "shortDetail")) ?? string.Empty,
            Str(Prop(status, "period")),
            Str(Prop(status, "overs")),
            string.Equals(Str(Prop(type, "name")), "STATUS_HALFTIME", StringComparison.OrdinalIgnoreCase));
        var firstCompetition = Items(Prop(element, "competitions")).FirstOrDefault();
        var title = Str(Prop(element, "name")) ?? string.Empty;
        var venue = Venue(Prop(firstCompetition, "venue"));

        if (sport == Sport.TENNIS && Prop(element, "groupings") is { ValueKind: JsonValueKind.Array } groupings)
        {
            foreach (var grouping in groupings.EnumerateArray())
            {
                var group = Str(Prop(Prop(grouping, "grouping"), "displayName"));
                foreach (var competition in Items(Prop(grouping, "competitions")))
                {
                    var round = Str(Prop(Prop(competition, "round"), "displayName"));
                    var subtitle = string.Join(" · ", new[] { group, round }
                        .Where(part => !string.IsNullOrWhiteSpace(part)));
                    var players = ParseCompetitors(competition, sport);
                    yield return new Match(
                        id + "-" + (Str(Prop(competition, "id")) ?? string.Empty),
                        sport, leagueSlug, leagueName, start, state, statusText,
                        players, clock, Broadcasts(element, competition), Array.Empty<MatchEvent>(),
                        Feed: feed,
                        Title: string.Join(" v ", players.Select(player => player.Team.Name)),
                        Subtitle: string.IsNullOrEmpty(subtitle) ? null : subtitle);
                }
            }

            yield break;
        }

        if (sport == Sport.RACING)
        {
            var index = 0;
            foreach (var competition in Items(Prop(element, "competitions")))
            {
                index++;
                if (index > 3 || Int(Prop(Prop(competition, "status"), "order")) is > 3)
                {
                    continue;
                }

                var session = SessionCode(competition);
                yield return new Match(
                    id + "-" + index.ToString(CultureInfo.InvariantCulture),
                    sport, leagueSlug, session ?? leagueName, start, state, statusText,
                    Array.Empty<Competitor>(), clock with { Period = session },
                    Broadcasts(element, competition), Array.Empty<MatchEvent>(),
                    Feed: feed, Title: title,
                    Subtitle: Str(Prop(Prop(competition, "type"), "abbreviation")),
                    Venue: Venue(Prop(element, "circuit")));
            }

            yield break;
        }

        if (sport == Sport.MMA)
        {
            var fights = Items(Prop(element, "competitions"));
            var main = fights.LastOrDefault();
            var mmaState = fights.Select(fight => State(Prop(Prop(fight, "status"), "type"))).ToArray();
            var resolved = mmaState.Contains(MatchState.IN) ? MatchState.IN
                : mmaState.All(item => item == MatchState.POST) ? MatchState.POST
                : mmaState.All(item => item == MatchState.CANCELLED) ? MatchState.CANCELLED
                : MatchState.PRE;
            yield return new Match(
                id, sport, leagueSlug, leagueName,
                Date(Prop(fights.FirstOrDefault(), "date")) is { } fightDate && fightDate > 0 ? fightDate : start,
                resolved, statusText,
                main.ValueKind == JsonValueKind.Undefined ? Array.Empty<Competitor>() : ParseCompetitors(main, sport),
                clock, Broadcasts(element, main), ParseDetailEvents(main),
                Feed: feed, Title: title,
                Subtitle: Str(Prop(Prop(main, "type"), "abbreviation")),
                Venue: Venue(Prop(main, "venue")));
            yield break;
        }

        var first = Items(Prop(element, "competitions")).FirstOrDefault();
        if (first.ValueKind != JsonValueKind.Undefined)
        {
            yield return new Match(
                id, sport, leagueSlug, leagueName,
                Date(Prop(first, "date")) is { } date && date > 0 ? date : start,
                state, statusText,
                ParseCompetitors(first, sport), clock, Broadcasts(element, first),
                ParseDetailEvents(first).Concat(ParseEvents(element)).ToArray(),
                Feed: feed, Title: title, Venue: venue);
        }
    }

    private static string? Venue(JsonElement value)
    {
        var name = Str(Prop(value, "fullName"));
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var address = Prop(value, "address");
        return string.Join(", ", new[] { name, Str(Prop(address, "city")), Str(Prop(address, "country")) }
            .Where(part => !string.IsNullOrWhiteSpace(part)).Distinct(StringComparer.Ordinal));
    }

    private static IReadOnlyList<Broadcast> Broadcasts(JsonElement element, JsonElement competition)
    {
        var geo = Items(Prop(competition, "geoBroadcasts"))
            .Select(item => new Broadcast(
                Str(Prop(Prop(item, "media"), "shortName")) ?? string.Empty,
                Str(Prop(item, "region"))?.ToUpperInvariant()))
            .Where(item => item.Name.Length > 0).ToArray();
        if (geo.Length > 0)
        {
            return geo.DistinctBy(item => item.Name).ToArray();
        }

        var items = Prop(element, "broadcasts").ValueKind == JsonValueKind.Array
            ? Items(Prop(element, "broadcasts"))
            : Items(Prop(competition, "broadcasts"));
        return items.SelectMany(item =>
            {
                var market = Str(Prop(item, "market"));
                var names = Items(Prop(item, "names")).Select(name => Str(name)).ToArray();
                var single = Str(Prop(item, "name"));
                return names.Length > 0
                    ? names.Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => new Broadcast(name!, market))
                    : single is null ? Array.Empty<Broadcast>() : new[] { new Broadcast(single, market) };
            })
            .DistinctBy(item => item.Name).ToArray();
    }

    private static IReadOnlyList<MatchEvent> ParseDetailEvents(JsonElement competition)
    {
        var result = new List<MatchEvent>();
        foreach (var detail in Items(Prop(competition, "details")))
        {
            var scoring = Bool(Prop(detail, "scoringPlay"));
            var kind = scoring
                ? Bool(Prop(detail, "ownGoal")) ? MatchEventKind.OWN_GOAL
                : Bool(Prop(detail, "penaltyKick")) ? MatchEventKind.PENALTY_GOAL
                : MatchEventKind.GOAL
                : Bool(Prop(detail, "redCard")) ? MatchEventKind.RED_CARD
                : Bool(Prop(detail, "yellowCard")) ? MatchEventKind.YELLOW_CARD
                : (MatchEventKind?)null;
            if (kind is null)
            {
                continue;
            }

            var players = Items(Prop(detail, "athletesInvolved"))
                .Select(player => Str(Prop(player, "displayName")))
                .Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!).ToArray();
            result.Add(new MatchEvent(
                kind.Value,
                Str(Prop(Prop(detail, "clock"), "displayValue")),
                Str(Prop(Prop(detail, "team"), "id")),
                players.Length > 0 ? players : null,
                Str(Prop(Prop(detail, "type"), "text"))));
        }

        return result;
    }

    private static IReadOnlyList<Competitor> ParseCompetitors(JsonElement competition, Sport sport)
    {
        var result = new List<Competitor>();
        foreach (var entry in Items(Prop(competition, "competitors")))
        {
            var teamElement = Prop(entry, "team");
            var athleteElement = Prop(entry, "athlete");
            var isAthlete = teamElement.ValueKind == JsonValueKind.Undefined && athleteElement.ValueKind != JsonValueKind.Undefined;
            var source = isAthlete ? athleteElement : teamElement;
            var team = new Team(
                Str(Prop(source, "id")) ?? Str(Prop(entry, "id")) ?? string.Empty,
                Str(Prop(source, "displayName")) ?? Str(Prop(source, "name")) ?? string.Empty,
                Str(Prop(source, "shortDisplayName")) ?? Str(Prop(source, "shortName"))
                    ?? Str(Prop(source, "displayName")) ?? string.Empty,
                Str(Prop(source, "abbreviation")) ?? string.Empty,
                Str(Prop(source, "location")),
                Logo(source),
                isAthlete,
                Str(Prop(Prop(source, "flag"), "altText")));
            var scoreElement = Prop(entry, "score");
            var periods = Items(Prop(scoreElement, "linescores"))
                .Select(line => new PeriodScore(
                    Int(Prop(line, "value")) ?? 0,
                    Int(Prop(line, "tiebreak"))))
                .ToArray();
            var scoreText = scoreElement.ValueKind == JsonValueKind.String
                ? Str(scoreElement)
                : Str(Prop(scoreElement, "displayValue"))
                  ?? Str(Prop(scoreElement, "value"))
                  ?? string.Empty;
            var score = sport == Sport.RACING || string.IsNullOrEmpty(scoreText)
                ? null
                : new Score(scoreText, Int(scoreText), periods.Length > 0 ? periods : null);
            result.Add(new Competitor(
                team,
                string.Equals(Str(Prop(entry, "homeAway")), "home", StringComparison.OrdinalIgnoreCase) || Bool(Prop(entry, "home")),
                Prop(entry, "winner") is { ValueKind: JsonValueKind.True } ? true
                : Prop(entry, "winner") is { ValueKind: JsonValueKind.False } ? false : null,
                score));
        }

        return result;
    }

    private static IReadOnlyList<MatchEvent> ParseEvents(JsonElement element)
    {
        var result = new List<MatchEvent>();
        foreach (var key in Items(Prop(element, "keyEvents")))
        {
            var type = Str(Prop(Prop(key, "type"), "type"))
                ?? Str(Prop(key, "type"))
                ?? string.Empty;
            var kind = EventKind(type);
            if (kind is null)
            {
                continue;
            }

            var players = Items(Prop(key, "athletesInvolved"))
                .Select(player => Str(Prop(player, "displayName")))
                .Concat(Items(Prop(key, "participants")).Select(part =>
                    Str(Prop(Prop(part, "athlete"), "displayName"))))
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!)
                .ToArray();
            result.Add(new MatchEvent(
                kind.Value,
                Str(Prop(Prop(key, "clock"), "displayValue")) ?? Str(Prop(key, "clock")),
                Str(Prop(Prop(key, "team"), "id")),
                players.Length > 0 ? players : null,
                Str(Prop(key, "text"))));
        }

        return result;
    }

    private static MatchEventKind? EventKind(string type)
    {
        var value = type.ToLowerInvariant();
        if (value.Contains("own-goal") || value.Contains("owngoal")) return MatchEventKind.OWN_GOAL;
        if (value.Contains("penalty") && value.Contains("goal")) return MatchEventKind.PENALTY_GOAL;
        if (value.Contains("goal") || value.Contains("touchdown")) return MatchEventKind.GOAL;
        if (value.Contains("yellow-card") || value.Contains("yellowcard")) return MatchEventKind.YELLOW_CARD;
        if (value.Contains("red-card") || value.Contains("redcard")) return MatchEventKind.RED_CARD;
        if (value.Contains("substitution")) return MatchEventKind.SUBSTITUTION;
        if (value.Contains("wicket")) return MatchEventKind.WICKET;
        if (value.Contains("kickoff")) return MatchEventKind.KICKOFF;
        if (value.Contains("halftime") || value.Contains("half-time")) return MatchEventKind.HALF_TIME;
        if (value.Contains("end-regular-time") || value.Contains("fulltime")) return MatchEventKind.FULL_TIME;
        return null;
    }

    internal static IReadOnlyList<Match> ParseCricketHeader(string json)
    {
        using var document = JsonDocument.Parse(json);
        var result = new List<Match>();
        var sports = Items(Prop(document.RootElement, "sports"));
        foreach (var sport in sports)
        {
            foreach (var league in Items(Prop(sport, "leagues")))
            {
                var slug = Str(Prop(league, "slug")) ?? Str(Prop(league, "id")) ?? "all";
                var name = Str(Prop(league, "shortName")) ?? Str(Prop(league, "name")) ?? "Cricket";
                foreach (var game in Items(Prop(league, "events")))
                {
                    var scores = Items(Prop(game, "competitors"))
                        .Select(competitor => Str(Prop(competitor, "score")) ?? string.Empty).ToArray();
                    var competitors = new List<Competitor>();
                    foreach (var competitor in Items(Prop(game, "competitors")))
                    {
                        var text = Str(Prop(competitor, "score")) ?? string.Empty;
                        var score = string.IsNullOrWhiteSpace(text) ? null : CricketScore(text);
                        competitors.Add(new Competitor(
                            new Team(
                                Str(Prop(competitor, "id")) ?? string.Empty,
                                Str(Prop(competitor, "displayName")) ?? Str(Prop(competitor, "name")) ?? string.Empty,
                                Str(Prop(competitor, "name")) ?? Str(Prop(competitor, "displayName")) ?? string.Empty,
                                Str(Prop(competitor, "abbreviation")) ?? string.Empty,
                                null,
                                Logo(competitor)),
                            string.Equals(Str(Prop(competitor, "homeAway")), "home", StringComparison.OrdinalIgnoreCase),
                            Prop(competitor, "winner") is { ValueKind: JsonValueKind.True } ? true
                                : Prop(competitor, "winner") is { ValueKind: JsonValueKind.False } ? false : null,
                            score));
                    }

                    var full = Prop(game, "fullStatus");
                    var summary = Str(Prop(full, "summary"));
                    var stateValue = Str(Prop(Prop(full, "type"), "state")) ?? Str(Prop(game, "status")) ?? string.Empty;
                    var state = stateValue switch
                    {
                        "in" => MatchState.IN,
                        "post" or "complete" => summary?.Contains("abandon", StringComparison.OrdinalIgnoreCase) == true
                            ? MatchState.CANCELLED : MatchState.POST,
                        _ => MatchState.PRE,
                    };
                    result.Add(new Match(
                        Str(Prop(game, "id")) ?? string.Empty,
                        Sport.CRICKET, slug, name, Date(Prop(game, "date")), state,
                        string.IsNullOrEmpty(summary) ? Str(Prop(game, "summary")) ?? string.Empty : summary,
                        competitors,
                        new MatchClock(string.Empty, Str(Prop(full, "period")), CricketOvers(scores)),
                        Feed: SportsCatalog.CricketAll,
                        Title: Str(Prop(game, "name")) ?? string.Empty));
                }
            }
        }

        return result;
    }

    private static Score CricketScore(string text)
    {
        var space = text.IndexOf(" (", StringComparison.Ordinal);
        var display = (space < 0 ? text : text[..space]).Trim();
        var runs = new string(display.TakeWhile(char.IsDigit).ToArray());
        return new Score(display, int.TryParse(runs, out var value) ? value : null);
    }

    private static string? CricketOvers(IEnumerable<string> scores)
    {
        string? overs = null;
        foreach (var text in scores)
        {
            var match = RegexMatch.Match(text, @"\((\d+(?:\.\d)?)(?:/\d+)? ov");
            if (match.Success)
            {
                overs = match.Groups[1].Value;
            }
        }

        return overs;
    }

    internal static MatchSummary? ParseSummary(Match match, string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var header = Prop(root, "header");
        var competitions = Items(Prop(header, "competitions"));
        var competition = competitions.FirstOrDefault();
        var fresh = match;
        if (competition.ValueKind != JsonValueKind.Undefined)
        {
            var status = Prop(competition, "status");
            var type = Prop(status, "type");
            var competitors = ParseCompetitors(competition, match.Sport);
            if (match.Sport == Sport.CRICKET)
            {
                var texts = competitors.Select(item => item.Score?.Text ?? string.Empty).ToArray();
                competitors = competitors.Select(item => item with { Score = CricketScore(item.Score?.Text ?? string.Empty) }).ToArray();
                fresh = fresh with
                {
                    Competitors = competitors,
                    Clock = new MatchClock(string.Empty, match.Clock?.Period, CricketOvers(texts)),
                    StatusText = Str(Prop(status, "summary")) ?? match.StatusText,
                    State = State(type),
                };
            }
            else
            {
                fresh = fresh with
                {
                    Competitors = competitors,
                    Clock = new MatchClock(
                        Str(Prop(status, "displayClock")) ?? match.Clock?.Display ?? string.Empty,
                        Str(Prop(status, "period")) ?? match.Clock?.Period,
                        match.Clock?.Overs,
                        string.Equals(Str(Prop(type, "name")), "STATUS_HALFTIME", StringComparison.OrdinalIgnoreCase)),
                    State = State(type),
                    StatusText = Str(Prop(type, "shortDetail")) ?? Str(Prop(type, "description")) ?? match.StatusText,
                };
            }
        }

        var timeline = ParseEvents(root);
        var stats = new List<StatLine>();
        foreach (var team in Items(Prop(Prop(root, "boxscore"), "teams")))
        {
            foreach (var stat in Items(Prop(team, "statistics")))
            {
                var label = Str(Prop(stat, "label")) ?? string.Empty;
                var name = Str(Prop(stat, "name")) ?? label;
                if (stats.Any(line => line.Name == name))
                {
                    continue;
                }

                var display = Str(Prop(stat, "displayValue")) ?? Str(Prop(stat, "value"));
                stats.Add(new StatLine(name, label, display, null));
            }
        }

        var lineups = new List<Lineup>();
        foreach (var roster in Items(Prop(root, "rosters")))
        {
            var teamId = Str(Prop(Prop(roster, "team"), "id")) ?? string.Empty;
            var players = Items(Prop(roster, "roster")).ToArray();
            lineups.Add(new Lineup(
                teamId,
                Str(Prop(roster, "formation")),
                players.Where(player => Bool(Prop(player, "starter"))).Select(ParsePlayer).ToArray(),
                players.Where(player => !Bool(Prop(player, "starter"))).Select(ParsePlayer).ToArray()));
        }

        var form = new Dictionary<string, IReadOnlyList<FormGame>>(StringComparer.Ordinal);
        foreach (var entry in Items(Prop(root, "lastFiveGames")))
        {
            var teamId = Str(Prop(Prop(entry, "team"), "id")) ?? string.Empty;
            if (!form.TryGetValue(teamId, out var games))
            {
                games = Array.Empty<FormGame>();
            }

            form[teamId] = games.Concat(new[]
            {
                new FormGame(
                    Date(Prop(entry, "gameDate")),
                    Str(Prop(entry, "gameResult")) ?? string.Empty,
                    Str(Prop(Prop(entry, "opponent"), "displayName")) ?? string.Empty,
                    !string.Equals(Str(Prop(entry, "atVs")), "@", StringComparison.Ordinal),
                    Str(Prop(entry, "score")) ?? string.Empty),
            }).ToArray();
        }

        return new MatchSummary(fresh, timeline, stats, lineups, form);
    }

    private static LineupPlayer ParsePlayer(JsonElement element)
    {
        var athlete = Prop(element, "athlete");
        return new LineupPlayer(
            Str(Prop(athlete, "displayName")) ?? string.Empty,
            Str(Prop(athlete, "jersey")),
            Str(Prop(Prop(element, "position"), "name")),
            Bool(Prop(element, "subbedIn")),
            Bool(Prop(element, "subbedOut")));
    }

    internal static StandingsTable? ParseStandings(League league, string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var groups = new List<StandingsGroup>();
        foreach (var source in RootGroups(root))
        {
            var rows = new List<StandingsRow>();
            foreach (var entry in Items(Prop(Prop(source, "standings"), "entries")))
            {
                var stats = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var stat in Items(Prop(entry, "stats")))
                {
                    var name = Str(Prop(stat, "name"));
                    var value = Str(Prop(stat, "displayValue")) ?? Str(Prop(stat, "value"));
                    if (name is not null && value is not null && !stats.ContainsKey(name))
                    {
                        stats[name] = value;
                    }
                }

                var teamElement = Prop(entry, "team");
                if (teamElement.ValueKind == JsonValueKind.Undefined)
                {
                    teamElement = Prop(entry, "athlete");
                }

                var team = new Team(
                    Str(Prop(teamElement, "id")) ?? string.Empty,
                    Str(Prop(teamElement, "displayName")) ?? Str(Prop(teamElement, "name")) ?? string.Empty,
                    Str(Prop(teamElement, "shortDisplayName")) ?? Str(Prop(teamElement, "shortName")) ?? string.Empty,
                    Str(Prop(teamElement, "abbreviation")) ?? string.Empty,
                    null,
                    Logo(teamElement));
                var wins = Stat(stats, "wins", "gamesWon") ?? 0;
                var losses = Stat(stats, "losses", "gamesLost") ?? 0;
                var ties = Stat(stats, "ties", "gamesDrawn") ?? 0;
                var played = Stat(stats, "gamesPlayed", "played") ?? wins + losses + ties;
                rows.Add(new StandingsRow(
                    Stat(stats, "rank", "playoffSeed") ?? rows.Count + 1,
                    team,
                    played,
                    wins,
                    ties,
                    losses,
                    Stat(stats, "pointsFor", "avgPointsFor") ?? 0,
                    Stat(stats, "pointsAgainst", "avgPointsAgainst") ?? 0,
                    Stat(stats, "pointDifferential", "pointsDifference") ?? wins - losses,
                    Stat(stats, "points", "avgPoints") ?? wins,
                    Str(Prop(Prop(entry, "note"), "description")),
                    0,
                    Str(Prop(entry, "winPercent")) ?? WinPercent(wins, losses, ties),
                    Str(Prop(entry, "gamesBehind")) ?? string.Empty));
            }

            if (rows.Count > 0)
            {
                groups.Add(new StandingsGroup(Str(Prop(source, "name")) ?? string.Empty, rows));
            }
        }

        return groups.Count == 0 ? null : new StandingsTable(league.Key, groups);
    }

    internal static Ranking? ParseTennisRanking(League league, string json)
    {
        using var document = JsonDocument.Parse(json);
        var groups = new List<RankingGroup>();
        foreach (var ranking in Items(Prop(document.RootElement, "rankings")))
        {
            var rows = Items(Prop(ranking, "ranks")).Select((entry, index) =>
            {
                var athlete = Prop(entry, "athlete");
                return new RankingRow(
                    Int(Prop(entry, "current")) ?? index + 1,
                    new Team(
                        Str(Prop(athlete, "id")) ?? string.Empty,
                        Str(Prop(athlete, "displayName")) ?? string.Empty,
                        Str(Prop(athlete, "shortName")) ?? string.Empty,
                        string.Empty,
                        Str(Prop(Prop(athlete, "flag"), "altText")),
                        Logo(athlete),
                        true,
                        Str(Prop(Prop(athlete, "flag"), "altText"))),
                    Int(Prop(entry, "points")) ?? 0);
            }).ToArray();
            groups.Add(new RankingGroup(Str(Prop(ranking, "name")) ?? "Players", rows));
        }

        return groups.Count == 0 ? null : new Ranking(league.Key, groups);
    }

    internal static Ranking? ParseRacingRanking(League league, string json)
    {
        var table = ParseStandings(league, json);
        if (table is null)
        {
            return null;
        }

        var groups = table.Groups.Select(group => new RankingGroup(
            group.Name,
            group.Rows.Select(row => new RankingRow(row.Rank, row.Team, row.Points)).ToArray()))
            .ToArray();
        return new Ranking(league.Key, groups);
    }

    internal static IReadOnlyList<Team> ParseTeams(string json)
    {
        using var document = JsonDocument.Parse(json);
        var result = new List<Team>();
        foreach (var sport in Items(Prop(document.RootElement, "sports")))
        {
            foreach (var league in Items(Prop(sport, "leagues")))
            {
                foreach (var entry in Items(Prop(league, "teams")))
                {
                    result.Add(new Team(
                        Str(Prop(entry, "id")) ?? string.Empty,
                        Str(Prop(entry, "displayName")) ?? Str(Prop(entry, "name")) ?? string.Empty,
                        Str(Prop(entry, "shortDisplayName")) ?? Str(Prop(entry, "shortName")) ?? string.Empty,
                        Str(Prop(entry, "abbreviation")) ?? string.Empty,
                        Str(Prop(entry, "location")),
                        Logo(entry)));
                }
            }
        }

        return result;
    }

    private static IEnumerable<JsonElement> RootGroups(JsonElement root)
    {
        if (root.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in children.EnumerateArray())
            {
                yield return child;
            }

            yield break;
        }

        yield return root;
    }

    private static string WinPercent(int wins, int losses, int ties)
    {
        var games = wins + losses + ties;
        if (games == 0)
        {
            return string.Empty;
        }

        var value = (wins * 1000 + ties * 500) / games;
        return value >= 1000
            ? "1.000"
            : "." + value.ToString("D3", CultureInfo.InvariantCulture);
    }

    private static int? Stat(IReadOnlyDictionary<string, string> stats, params string[] names)
    {
        foreach (var name in names)
        {
            if (stats.TryGetValue(name, out var value) && int.TryParse(value, out var number))
            {
                return number;
            }
        }

        return null;
    }

    private static string? SessionCode(JsonElement competition)
    {
        foreach (var note in Items(Prop(competition, "notes")))
        {
            var code = Str(Prop(note, "type"));
            if (string.IsNullOrWhiteSpace(code))
            {
                continue;
            }

            return code.ToLowerInvariant() switch
            {
                "fp1" => "PRACTICE_1",
                "fp2" => "PRACTICE_2",
                "fp3" => "PRACTICE_3",
                "ss" => "SPRINT_QUALIFYING",
                "sr" => "SPRINT",
                "qual" => "QUALIFYING",
                "race" => "RACE",
                _ => code,
            };
        }

        return null;
    }

    private static MatchState State(JsonElement type)
    {
        var name = Str(Prop(type, "name")) ?? string.Empty;
        if (name.Contains("POSTPONED", StringComparison.OrdinalIgnoreCase))
        {
            return MatchState.POSTPONED;
        }

        if (name.Contains("CANCEL", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("ABANDON", StringComparison.OrdinalIgnoreCase))
        {
            return MatchState.CANCELLED;
        }

        return Str(Prop(type, "state")) switch
        {
            "in" => MatchState.IN,
            "post" => MatchState.POST,
            _ => MatchState.PRE,
        };
    }

    private static string? Logo(JsonElement team)
    {
        var logo = Str(Prop(team, "logo")) ?? Str(Prop(team, "logoURL"));
        var logos = Prop(team, "logos");
        if (string.IsNullOrWhiteSpace(logo) && logos.ValueKind == JsonValueKind.Array)
        {
            logo = Items(logos).Select(item => Str(Prop(item, "href"))).FirstOrDefault(url => !string.IsNullOrWhiteSpace(url));
        }

        if (string.IsNullOrWhiteSpace(logo))
        {
            return null;
        }

        const string host = "://a.espncdn.com";
        var index = logo.IndexOf(host, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return logo;
        }

        var path = logo[(index + host.Length)..];
        return path.StartsWith("/i/", StringComparison.Ordinal)
            ? "https://a.espncdn.com/combiner/i?img=" + path + "&w=96&h=96"
            : logo;
    }

    private static long Date(JsonElement value)
    {
        var text = Str(value);
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        return DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed.ToUnixTimeMilliseconds()
            : 0;
    }

    private static int? Int(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private static int? Int(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String => Int(value.GetString()),
            _ => null,
        };

    private static bool Bool(JsonElement value) =>
        value.ValueKind is JsonValueKind.True;

    private static string? Str(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };

    private static IEnumerable<JsonElement> Items(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : Enumerable.Empty<JsonElement>();

    private static JsonElement Prop(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value
            : default;

    private static bool TryProp(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    private static string Esc(string value) => Uri.EscapeDataString(value);

    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
