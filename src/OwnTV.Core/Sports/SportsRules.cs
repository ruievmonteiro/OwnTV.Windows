using System.Globalization;
using System.Text;

namespace OwnTV.Core.Sports;

/// <summary>Pure timing and ordering rules shared by the repository, the UI and the tests.</summary>
public static class SportsRules
{
    public const long MinAgeMs = 10_000;
    public const long PauseMs = 15 * 60_000;
    public const long BackoffStepMs = 30_000;
    public const long RebuildRetryMs = 5 * 60_000;
    public const long WatchBeforeMs = 30 * 60_000;
    public const long WatchAfterMs = 30 * 60_000;
    public const long AssumedLengthMs = 2 * 60 * 60_000;
    public const long AheadMs = 36 * 60 * 60_000;
    public const long KeepAfterEndMs = 12 * 60 * 60_000;
    public const long AssumedMatchLengthMs = 3 * 60 * 60_000;
    public const long HomeSoonMs = 60 * 60_000;
    public const long HomeStaleMs = 3 * 60 * 60_000;
    public const int HomeMaxCards = 12;
    public static readonly long[] BackoffMs = { 30_000, 60_000, 120_000, 300_000 };

    public static long? PauseAfter(int statusCode) => statusCode is 403 or 429
        ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + PauseMs
        : null;

    public static int RebuildHours(AutoRebuild mode) => mode switch
    {
        AutoRebuild.H1 => 1,
        AutoRebuild.H2 => 2,
        AutoRebuild.H4 => 4,
        AutoRebuild.H8 => 8,
        _ => 0,
    };

    public static bool IsEffectivelyLive(Match match, long nowMs) =>
        match.State == MatchState.IN ||
        (match.State == MatchState.PRE && match.StartMs <= nowMs && nowMs - match.StartMs < 3 * 60 * 60_000);

    public static long NextEspnDayMs(long nowMs)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(nowMs).UtcDateTime, zone);
        var next = local.Date.AddDays(1);
        return new DateTimeOffset(next, zone.GetUtcOffset(next)).ToUnixTimeMilliseconds();
    }

    public static bool Keeps(Match match, long nowMs) => match.State switch
    {
        MatchState.IN => true,
        MatchState.POSTPONED or MatchState.CANCELLED => false,
        MatchState.PRE => match.StartMs <= nowMs + AheadMs &&
            nowMs < match.StartMs + AssumedMatchLengthMs + KeepAfterEndMs,
        MatchState.POST => nowMs < match.StartMs + AssumedMatchLengthMs + KeepAfterEndMs,
        _ => false,
    };

    public static SportsBoard Prune(SportsBoard board, long nowMs)
    {
        var today = Prune(board.Today, nowMs);
        var tomorrow = Prune(board.Tomorrow, nowMs);
        var keys = today.Values.Concat(tomorrow.Values).SelectMany(matches => matches)
            .Select(match => match.Key)
            .ToHashSet(StringComparer.Ordinal);
        return board with
        {
            Today = today,
            Tomorrow = tomorrow,
            Summaries = Filter(board.Summaries, keys),
            Standings = board.Standings,
            Rankings = board.Rankings,
            EndedAt = board.EndedAt.Where(pair => keys.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
        };
    }

    private static Dictionary<string, IReadOnlyList<Match>> Prune(
        IReadOnlyDictionary<string, IReadOnlyList<Match>> source,
        long nowMs) =>
        source.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<Match>)pair.Value.Where(match => Keeps(match, nowMs)).ToArray(),
            StringComparer.Ordinal);

    private static Dictionary<string, T> Filter<T>(
        IReadOnlyDictionary<string, T> source, HashSet<string> keys) =>
        source.Where(pair => keys.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    public static bool RebuildDue(
        SportsConfig config,
        IReadOnlyList<string> followed,
        long nowMs,
        long? rebuiltAtMs,
        bool failed,
        bool appStarted)
    {
        if (config.AutoRebuild == AutoRebuild.MANUAL)
        {
            return false;
        }

        if (rebuiltAtMs.HasValue && failed && nowMs - rebuiltAtMs.Value < RebuildRetryMs)
        {
            return false;
        }

        if (!rebuiltAtMs.HasValue || !followed.SequenceEqual(config.Leagues))
        {
            return true;
        }

        if (config.AutoRebuild == AutoRebuild.APP_START)
        {
            return appStarted && !rebuiltAtMs.HasValue;
        }

        var hours = RebuildHours(config.AutoRebuild);
        return hours > 0 && nowMs - rebuiltAtMs.Value >= hours * 60 * 60_000;
    }

    public static IReadOnlyList<Match> HomeRow(
        SportsBoard board,
        SportsConfig config,
        long nowMs)
    {
        var teamKeys = config.Teams.Select(team => team.Key)
            .ToHashSet(StringComparer.Ordinal);
        var followedLeagues = config.FollowedLeagues().ToHashSet(StringComparer.Ordinal);
        var followed = board.Matches
            .Where(match => match.State == MatchState.IN ||
                (match.State == MatchState.PRE && match.StartMs > nowMs - HomeStaleMs))
            .Where(match => IsMine(match, teamKeys) || followedLeagues.Contains(match.LeagueKey))
            .ToArray();
        if (!followed.Any(match =>
                match.State == MatchState.IN || match.StartMs - nowMs <= HomeSoonMs))
        {
            return Array.Empty<Match>();
        }

        return followed
            .OrderBy(match => match.State != MatchState.IN)
            .ThenBy(match => !IsMine(match, teamKeys))
            .ThenBy(match => match.StartMs)
            .Take(HomeMaxCards)
            .ToArray();
    }

    private static bool IsMine(Match match, HashSet<string> teams) =>
        match.Competitors.Any(competitor =>
            teams.Contains(new FollowedTeam(match.Sport, competitor.Team.Id, string.Empty).Key));

    public enum WatchResult
    {
        Open,
        TooEarly,
        Ended,
    }

    public static WatchResult Watch(Match match, long nowMs, long? endedAtMs = null)
    {
        if (match.State is MatchState.POSTPONED or MatchState.CANCELLED)
        {
            return WatchResult.Ended;
        }

        if (match.State == MatchState.IN)
        {
            return WatchResult.Open;
        }

        if (match.State == MatchState.PRE)
        {
            return nowMs >= match.StartMs - WatchBeforeMs
                ? WatchResult.Open
                : WatchResult.TooEarly;
        }

        var end = endedAtMs ?? match.StartMs + AssumedLengthMs;
        return nowMs <= end + WatchAfterMs ? WatchResult.Open : WatchResult.Ended;
    }

    public static long? WatchOpensAt(Match match) => match.State == MatchState.PRE
        ? match.StartMs - WatchBeforeMs
        : null;

    public static bool CalendarDue(
        long? savedAtMs,
        DateOnly month,
        DateOnly today,
        DateOnly focus,
        int refreshDays,
        bool cricket,
        bool hasPendingPre = false,
        bool rechecked = false,
        long? nowMs = null)
    {
        var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (cricket)
        {
            return !savedAtMs.HasValue ||
                now - savedAtMs.Value >= refreshDays * 24 * 60 * 60_000 ||
                (hasPendingPre && !rechecked);
        }

        if (!savedAtMs.HasValue)
        {
            return true;
        }

        if (month < today)
        {
            return hasPendingPre && !rechecked;
        }

        return now - savedAtMs.Value >= refreshDays * 24 * 60 * 60_000;
    }

    public static IReadOnlyList<MatchAlert> Diff(
        AlertSnapshot? before,
        Match current,
        SportsConfig config,
        string appLanguage)
    {
        var alerts = new List<MatchAlert>();
        var after = AlertSnapshot.From(current);
        var kinds = config.Alerts.EffectiveKinds;
        var wants = Wants(current, config);
        if (!wants || before is null)
        {
            return alerts;
        }

        static bool Finished(string state) => state is "POST" or "POSTPONED" or "CANCELLED";

        if (before.State == "PRE" && after.State == "IN" && kinds.Contains(GoalAlertKind.KICKOFF_FULL_TIME))
        {
            alerts.Add(new MatchAlert(MatchAlertKind.KICKOFF, current));
        }

        if (before.State != "IN" && after.State == "IN" && kinds.Contains(GoalAlertKind.KICKOFF_FULL_TIME))
        {
            alerts.Add(new MatchAlert(MatchAlertKind.KICKOFF, current));
        }

        if (Current.ScoreSports.Contains(current.Sport))
        {
            var homeBefore = ParseScore(before.Home);
            var homeAfter = ParseScore(after.Home);
            var awayBefore = ParseScore(before.Away);
            var awayAfter = ParseScore(after.Away);
            if (homeAfter > homeBefore || awayAfter > awayBefore)
            {
                if (kinds.Contains(GoalAlertKind.GOALS))
                {
                    var scoringTeam = homeAfter > homeBefore ? current.Home : current.Away;
                    var scorer = current.Events?
                        .LastOrDefault(e => e.Kind is MatchEventKind.GOAL or MatchEventKind.PENALTY_GOAL or
                            MatchEventKind.OWN_GOAL)
                        ?.Players?.FirstOrDefault();
                    alerts.Add(new MatchAlert(
                        MatchAlertKind.GOAL, current, scoringTeam?.Id, scorer));
                }
            }
            else if ((homeAfter < homeBefore || awayAfter < awayBefore) &&
                kinds.Contains(GoalAlertKind.GOALS))
            {
                alerts.Add(new MatchAlert(MatchAlertKind.CORRECTED, current));
            }
        }
        else if (current.Sport == Sport.CRICKET && after.HomeWickets > before.HomeWickets ||
            current.Sport == Sport.CRICKET && after.AwayWickets > before.AwayWickets)
        {
            if (kinds.Contains(GoalAlertKind.GOALS))
            {
                alerts.Add(new MatchAlert(MatchAlertKind.WICKET, current));
            }
        }

        if (after.RedCards > before.RedCards && kinds.Contains(GoalAlertKind.RED_CARDS))
        {
            var player = current.Events?.LastOrDefault(e => e.Kind == MatchEventKind.RED_CARD)
                ?.Players?.FirstOrDefault();
            alerts.Add(new MatchAlert(MatchAlertKind.RED_CARD, current, null, player));
        }

        if (!before.HalfTime && after.HalfTime && kinds.Contains(GoalAlertKind.HALF_TIME))
        {
            alerts.Add(new MatchAlert(MatchAlertKind.HALF_TIME, current));
        }

        if (before.State != "POST" && after.State == "POST" &&
            kinds.Contains(GoalAlertKind.KICKOFF_FULL_TIME))
        {
            alerts.Add(new MatchAlert(MatchAlertKind.FULL_TIME, current));
        }

        if (after.State is "POSTPONED" or "CANCELLED" && before.State != after.State &&
            kinds.Contains(GoalAlertKind.KICKOFF_FULL_TIME))
        {
            alerts.Add(new MatchAlert(MatchAlertKind.POSTPONED, current));
        }

        return alerts.Where(alert => Finished(before.State) == false).Distinct().ToArray();
    }

    private static int ParseScore(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var digits = new string(text.TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var value) ? value : 0;
    }

    public static bool Wants(Match match, SportsConfig config)
    {
        if (!config.Alerts.Enabled)
        {
            return false;
        }

        var myTeams = match.Home is not null && config.Teams.Any(team =>
            team.Sport == match.Sport && team.Id == match.Home.Id) ||
            match.Away is not null && config.Teams.Any(team =>
                team.Sport == match.Sport && team.Id == match.Away.Id);
        var myLeagues = config.FollowedLeagues().Contains(match.LeagueKey);
        return config.Alerts.MyTeams && myTeams || config.Alerts.FollowedLeagues && myLeagues;
    }

    public static IReadOnlyList<LeagueCard> LeagueCards(
        SportsBoard board,
        IReadOnlyDictionary<string, MatchSummary> summaries,
        long nowMs)
    {
        var cards = new List<LeagueCard>();
        foreach (var league in SportsCatalog.Leagues)
        {
            var matches = board.Matches.Where(match => match.LeagueKey == league.Key).ToArray();
            var next = matches
                .Where(match => match.State == MatchState.PRE && match.StartMs >= nowMs)
                .OrderBy(match => match.StartMs)
                .FirstOrDefault();
            Team? leader = null;
            int? points = null;
            if (board.Standings.TryGetValue(league.Key, out var table))
            {
                var row = table.Groups.SelectMany(group => group.Rows)
                    .OrderBy(row => row.Rank).FirstOrDefault();
                leader = row?.Team;
                points = row?.Points;
            }
            else if (board.Rankings.TryGetValue(league.Key, out var ranking))
            {
                var row = ranking.Groups.SelectMany(group => group.Rows)
                    .OrderBy(row => row.Rank).FirstOrDefault();
                leader = row?.Team;
                points = row?.Points;
            }

            cards.Add(new LeagueCard(league, leader, points, next));
        }

        return cards;
    }

    public static IReadOnlyList<Played> Suggest(
        SportsConfig config,
        int minPlays = 3)
    {
        var followed = config.FollowedLeagues().ToHashSet(StringComparer.Ordinal);
        var teamKeys = config.Teams.Select(team => team.Key).ToHashSet(StringComparer.Ordinal);
        return config.Played.Teams
            .Where(item => item.Count >= minPlays)
            .Where(item => !teamKeys.Contains(item.Name))
            .Concat(config.Played.Leagues.Where(item => item.Count >= minPlays)
                .Where(item => !followed.Contains(item.Name)))
            .OrderByDescending(item => item.Count)
            .Take(12)
            .ToArray();
    }

    public static IReadOnlyList<string> NormalizeWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<string>();
        }

        var normalized = new string(text!.Normalize(NormalizationForm.FormD)
                .Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                .ToArray())
            .Replace('ı', 'i')
            .Replace('ß', 's')
            .ToLowerInvariant();
        var builder = new StringBuilder();
        foreach (var character in normalized)
        {
            builder.Append(char.IsLetterOrDigit(character) ? character : ' ');
        }

        return builder.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word.Length > 1)
            .ToArray();
    }

    public static string PortableKey(string name) => string.Join(' ', NormalizeWords(name));

    public static bool NameMatches(string name, string query)
    {
        if (query.Length < 2)
        {
            return false;
        }

        var haystack = PortableKey(name);
        return NormalizeWords(query).All(word => haystack.Contains(word, StringComparison.Ordinal));
    }

    public static int QualityRank(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return 0;
        }

        return name.Contains("8K", StringComparison.OrdinalIgnoreCase) ? 5
            : name.Contains("UHD", StringComparison.OrdinalIgnoreCase) ? 4
            : name.Contains("FHD", StringComparison.OrdinalIgnoreCase) ? 3
            : name.Contains("HD", StringComparison.OrdinalIgnoreCase) ? 2
            : 0;
    }

    public static bool Accepts(SportsChannel channel, SportsConfig config, IReadOnlyList<string> languages)
    {
        if (!string.IsNullOrWhiteSpace(channel.Channel?.DrmScheme))
        {
            return false;
        }

        if (channel.QualityRank != 0 && channel.QualityRank < (int)config.MinQuality)
        {
            return false;
        }

        if (channel.Country is not null && config.Countries.Count > 0 &&
            !config.Countries.Contains(channel.Country, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        if (channel.Language is not null && languages.Count > 0 &&
            !languages.Contains(channel.Language, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static IReadOnlyList<WatchOption> RankWatch(
        IEnumerable<WatchOption> options,
        SportsConfig config,
        IReadOnlyList<string> languages)
    {
        var byChannel = new Dictionary<string, WatchOption>(StringComparer.Ordinal);
        foreach (var option in options)
        {
            var key = option.Channel.Channel?.Id.ToString() ?? option.Channel.Name;
            if (!byChannel.TryGetValue(key, out var existing) || option.Tier < existing.Tier)
            {
                byChannel[key] = option;
            }
        }

        return byChannel.Values
            .Where(option => Accepts(option.Channel, config, languages)
                && (!config.OnlyConfirmed || option.Tier <= WatchTier.EVENT)
                && (config.ShowLikely || option.Tier != WatchTier.LIKELY))
            .OrderBy(option => option.Tier)
            .ThenBy(option => IndexOf(languages, option.Channel.Language ?? string.Empty))
            .ToArray();
    }

    private static int IndexOf(IReadOnlyList<string> values, string value)
    {
        for (var index = 0; index < values.Count; index++)
        {
            if (string.Equals(values[index], value, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return values.Count;
    }
}

internal static class Current
{
    internal static readonly HashSet<Sport> ScoreSports = new()
    {
        Sport.SOCCER, Sport.HOCKEY, Sport.FOOTBALL, Sport.BASEBALL,
        Sport.RUGBY, Sport.RUGBY_LEAGUE, Sport.LACROSSE,
    };
}
