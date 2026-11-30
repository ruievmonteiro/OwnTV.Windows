using System.Text.Json.Serialization;

namespace OwnTV.Core.Sports;

/// <summary>Sport paths used by ESPN and by every Sports key. Order is the picker order.</summary>
public enum Sport
{
    SOCCER,
    BASKETBALL,
    TENNIS,
    CRICKET,
    RACING,
    HOCKEY,
    FOOTBALL,
    MMA,
    BASEBALL,
    GOLF,
    RUGBY,
    RUGBY_LEAGUE,
    AUSSIE_RULES,
    VOLLEYBALL,
    LACROSSE,
}

public static class SportPaths
{
    public static string Path(Sport sport) => sport switch
    {
        Sport.AUSSIE_RULES => "australian-football",
        Sport.RUGBY_LEAGUE => "rugby-league",
        Sport.MMA => "mma",
        _ => sport.ToString().ToLowerInvariant(),
    };

    public static Sport? FromPath(string? path) => path?.ToLowerInvariant() switch
    {
        "soccer" => Sport.SOCCER,
        "basketball" => Sport.BASKETBALL,
        "tennis" => Sport.TENNIS,
        "cricket" => Sport.CRICKET,
        "racing" => Sport.RACING,
        "hockey" => Sport.HOCKEY,
        "football" => Sport.FOOTBALL,
        "mma" => Sport.MMA,
        "baseball" => Sport.BASEBALL,
        "golf" => Sport.GOLF,
        "rugby" => Sport.RUGBY,
        "rugby-league" => Sport.RUGBY_LEAGUE,
        "australian-football" => Sport.AUSSIE_RULES,
        "volleyball" => Sport.VOLLEYBALL,
        "lacrosse" => Sport.LACROSSE,
        _ => null,
    };
}

/// <summary>One selectable competition. Brand names are kept as published, not translated.</summary>
public sealed record League(
    Sport Sport,
    string Slug,
    string Name,
    string Abbreviation = "",
    string? Country = null,
    bool HasTable = true,
    IReadOnlyList<string>? Aliases = null,
    bool NameMatches = true,
    int? Group = null)
{
    [JsonIgnore]
    public string Key => SportPaths.Path(Sport) + "/" + Slug;

    [JsonIgnore]
    public IReadOnlyList<string> SearchNames =>
        (NameMatches ? new[] { Name } : Array.Empty<string>())
            .Concat(Aliases ?? Array.Empty<string>())
            .ToArray();

    [JsonIgnore]
    public bool HasRanking =>
        Sport is Sport.RACING ||
        (Sport == Sport.TENNIS && Slug is "atp" or "wta");
}

/// <summary>A team, or a single athlete in tennis, racing and combat sports.</summary>
public sealed record Team(
    string Id,
    string Name,
    string ShortName = "",
    string Abbreviation = "",
    string? Location = null,
    string? LogoUrl = null,
    bool IsAthlete = false,
    string? Country = null)
{
    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(ShortName) ? Name : ShortName;
}

public sealed record PeriodScore(int Value, int? Tiebreak = null);

public sealed record Score(
    string Text,
    int? Value,
    IReadOnlyList<PeriodScore>? Periods = null);

public sealed record Competitor(Team Team, bool Home, bool? Winner = null, Score? Score = null);

public sealed record MatchClock(
    string Display,
    string? Period = null,
    string? Overs = null,
    bool HalfTime = false);

public sealed record Broadcast(string Name, string? Market = null);

public enum MatchEventKind
{
    GOAL,
    OWN_GOAL,
    PENALTY_GOAL,
    YELLOW_CARD,
    RED_CARD,
    SUBSTITUTION,
    WICKET,
    KICKOFF,
    HALF_TIME,
    FULL_TIME,
}

public sealed record MatchEvent(
    MatchEventKind Kind,
    string? Minute,
    string? TeamId,
    IReadOnlyList<string>? Players = null,
    string? Text = null);

public enum MatchState
{
    PRE,
    IN,
    POST,
    POSTPONED,
    CANCELLED,
}

/// <summary>One scoreboard row, independent of the sport's period format.</summary>
public sealed record Match(
    string Id,
    Sport Sport,
    string LeagueSlug,
    string LeagueName,
    long StartMs,
    MatchState State,
    string StatusText,
    IReadOnlyList<Competitor> Competitors,
    MatchClock? Clock = null,
    IReadOnlyList<Broadcast>? Broadcasts = null,
    IReadOnlyList<MatchEvent>? Events = null,
    long? EndedAtMs = null,
    string? Feed = null,
    string Title = "",
    string? Subtitle = null,
    string? Venue = null)
{
    [JsonIgnore]
    public string LeagueKey => Feed ?? SportPaths.Path(Sport) + "/" + LeagueSlug;

    [JsonIgnore]
    public string Key => LeagueKey + "#" + Id;

    [JsonIgnore]
    public bool IsLive => State == MatchState.IN;

    [JsonIgnore]
    public bool IsFinished => State is MatchState.POST or MatchState.POSTPONED or MatchState.CANCELLED;

    [JsonIgnore]
    public Team? Home => Competitors.FirstOrDefault(competitor => competitor.Home)?.Team
        ?? Competitors.FirstOrDefault()?.Team;

    [JsonIgnore]
    public Team? Away => Competitors.FirstOrDefault(competitor =>
        !competitor.Home && competitor.Team != Home)?.Team
        ?? Competitors.Skip(1).FirstOrDefault()?.Team;

    [JsonIgnore]
    public bool HasDetails => Competitors.Count == 2 && Competitors.All(competitor => !competitor.Team.IsAthlete);
}

public sealed record StatLine(string Name, string Label, string? Home, string? Away);

public sealed record LineupPlayer(
    string Name,
    string? Jersey = null,
    string? Position = null,
    bool SubbedIn = false,
    bool SubbedOut = false);

public sealed record Lineup(
    string TeamId,
    string? Formation = null,
    IReadOnlyList<LineupPlayer>? Starters = null,
    IReadOnlyList<LineupPlayer>? Bench = null);

public sealed record FormGame(
    long StartMs,
    string Result,
    string Opponent,
    bool Home,
    string Score);

public sealed record MatchSummary(
    Match Match,
    IReadOnlyList<MatchEvent> Timeline,
    IReadOnlyList<StatLine> Stats,
    IReadOnlyList<Lineup> Lineups,
    IReadOnlyDictionary<string, IReadOnlyList<FormGame>>? Form = null);

public sealed record StandingsRow(
    int Rank,
    Team Team,
    int Played,
    int Won,
    int Drawn,
    int Lost,
    int Scored,
    int Conceded,
    int Difference,
    int Points,
    string? Note = null,
    int OtLosses = 0,
    string WinPercent = "",
    string GamesBehind = "");

public sealed record StandingsGroup(string Name, IReadOnlyList<StandingsRow> Rows);

public sealed record StandingsTable(string LeagueKey, IReadOnlyList<StandingsGroup> Groups);

public sealed record RankingRow(int Rank, Team Team, int Points);

public sealed record RankingGroup(string Name, IReadOnlyList<RankingRow> Rows);

public sealed record Ranking(string LeagueKey, IReadOnlyList<RankingGroup> Groups);

public sealed record LeagueCard(League League, Team? Leader, int? LeaderPoints, Match? Next);

public enum FeedKind
{
    Scoreboard,
    Summary,
    Standings,
    Rankings,
}

public sealed record SportsFeed(FeedKind Kind, string Key, bool Tomorrow = false);

public sealed record FeedState(
    long? FetchedAtMs,
    long? AttemptedAtMs,
    int Failures = 0,
    IReadOnlyList<Match>? Matches = null);

public sealed record SportsBoard(
    IReadOnlyDictionary<string, IReadOnlyList<Match>> Today,
    IReadOnlyDictionary<string, IReadOnlyList<Match>> Tomorrow,
    IReadOnlyDictionary<string, MatchSummary> Summaries,
    IReadOnlyDictionary<string, StandingsTable> Standings,
    IReadOnlyDictionary<string, Ranking> Rankings,
    IReadOnlyList<string> Failing,
    bool Paused,
    long? RebuiltAtMs,
    IReadOnlyList<string> BuiltFor,
    Dictionary<string, long> EndedAt)
{
    public static SportsBoard Empty { get; } = new(
        new Dictionary<string, IReadOnlyList<Match>>(StringComparer.Ordinal),
        new Dictionary<string, IReadOnlyList<Match>>(StringComparer.Ordinal),
        new Dictionary<string, MatchSummary>(StringComparer.Ordinal),
        new Dictionary<string, StandingsTable>(StringComparer.Ordinal),
        new Dictionary<string, Ranking>(StringComparer.Ordinal),
        Array.Empty<string>(),
        false,
        null,
        Array.Empty<string>(),
        new Dictionary<string, long>(StringComparer.Ordinal));

    [JsonIgnore]
    public IEnumerable<Match> Matches => Today.Values.Concat(Tomorrow.Values).SelectMany(matches => matches);

    public Match? Find(string key) => Matches.FirstOrDefault(match => match.Key == key);

    public SportsBoard WithEnds(long nowMs)
    {
        foreach (var match in Matches.Where(match => match.State == MatchState.POST))
        {
            if (!EndedAt.ContainsKey(match.Key) && match.IsLive == false)
            {
                EndedAt[match.Key] = nowMs;
            }
        }

        return this;
    }
}

public sealed record CalendarMonth(
    DateOnly Month,
    IReadOnlyList<Match> Matches,
    long? SeasonStartMs,
    bool IsReady,
    long? SavedAtMs);

public sealed record AlertSnapshot(
    string State,
    string? Home,
    string? Away,
    int HomeWickets,
    int AwayWickets,
    int RedCards,
    bool HalfTime)
{
    public static AlertSnapshot From(Match match)
    {
        var homeScore = match.Competitors.FirstOrDefault(competitor => competitor.Home)?.Score;
        var awayScore = match.Competitors.FirstOrDefault(competitor => !competitor.Home)?.Score;
        var redCards = match.Events?.Count(e => e.Kind == MatchEventKind.RED_CARD) ?? 0;
        return new AlertSnapshot(
            match.State.ToString(),
            homeScore?.Text,
            awayScore?.Text,
            Wickets(homeScore?.Text),
            Wickets(awayScore?.Text),
            redCards,
            match.Clock?.HalfTime == true);
    }

    public static int Wickets(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var slash = text.LastIndexOf('/');
        if (slash < 0 || slash + 1 >= text.Length)
        {
            return 0;
        }

        var digits = new string(text.Skip(slash + 1).TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var value) ? value : 0;
    }
}

public enum MatchAlertKind
{
    KICKOFF,
    GOAL,
    WICKET,
    RED_CARD,
    HALF_TIME,
    FULL_TIME,
    POSTPONED,
    CORRECTED,
}

public sealed record MatchAlert(MatchAlertKind Kind, Match Match, string? TeamId = null, string? Player = null);

public enum SportsDemand
{
    Hub,
    HomeRow,
    Calendar,
    Leagues,
    MatchPage,
    LeaguePage,
    TeamPage,
    PlayerScore,
}

public sealed record SportsChannel(
    string Name,
    string? Country,
    string? Language,
    int QualityRank,
    bool IsGuideMatch = false,
    string? GuideTitle = null,
    Domain.Channel? Channel = null);

public enum WatchTier
{
    GUIDE,
    EVENT,
    REMEMBERED,
    LIKELY,
}

public sealed record WatchOption(SportsChannel Channel, WatchTier Tier, string? Reason = null);
