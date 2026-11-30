using OwnTV.Core.Ports;
using OwnTV.Core.Sports;

namespace OwnTV.Core.Tests;

/// <summary>Pure F7 rules: windows, home order, alerts, calendar refresh and Core-shaped facts.</summary>
public sealed class SportsF7Tests
{
    private const long Now = 1_800_000_000_000L;

    [Fact]
    public void CatalogContainsCanonicalLeaguesAndTeams()
    {
        Assert.Equal(15, Enum.GetValues<Sport>().Length);
        Assert.Equal(119, SportsCatalog.Leagues.Count);
        Assert.Equal(119, SportsCatalog.Leagues.Select(league => league.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(Sport.SOCCER, SportsCatalog.Find("soccer/eng.1")!.Sport);
        Assert.True(SportsCatalog.IsKnownKey("cricket/all"));
        Assert.False(SportsCatalog.IsKnownKey("soccer/missing"));
        Assert.Equal("australian-football", SportPaths.Path(Sport.AUSSIE_RULES));

        var names = SportsCatalog.CompetitionNames(Match(" soccer/eng.1 ".Replace(" ", string.Empty)));
        Assert.Contains("Premier League", names);
        Assert.Contains("EPL", names);
    }

    [Fact]
    public void ConfigSanitizesUnknownLeaguesAndOutOfRangeChoices()
    {
        var json = """
            {
              "leagues": ["soccer/eng.1", "soccer/eng.1", "soccer/unknown", "nope"],
              "liveRefreshSeconds": 999,
              "reminderLead": 7,
              "calendarRefreshDays": 8,
              "alerts": {"on": true, "kinds": ["GOALS", "GOALS"]},
              "played": {"t": {"soccer/7": {"n":"A","ab":"A","c":99}}}
            }
            """;
        var config = SportsConfig.FromJson(json);

        Assert.Equal(["soccer/eng.1"], config.Leagues);
        Assert.Equal(30, config.LiveRefreshSeconds);
        Assert.Equal(10, config.ReminderLeadMinutes);
        Assert.Equal(7, config.CalendarRefreshDays);
        Assert.Equal([GoalAlertKind.GOALS], config.Alerts.EffectiveKinds);
        Assert.Equal("soccer/7", Assert.Single(config.Played.Teams).Key);
        Assert.Equal(new[] { Sport.SOCCER }, config.OrderedSports().Take(1).ToArray());
    }

    [Fact]
    public void TimingRulesKeepLiveMatchesAndOpenWatchWindows()
    {
        var live = Match("soccer/eng.1") with { State = MatchState.IN };
        var soon = Match("soccer/eng.1") with { StartMs = Now + 30 * 60_000 };
        var far = Match("soccer/eng.1") with { StartMs = Now + 48 * 60 * 60_000 };
        var old = Match("soccer/eng.1") with
        {
            State = MatchState.POST,
            StartMs = Now - 20 * 60 * 60_000,
        };

        Assert.True(SportsRules.Keeps(live, Now));
        Assert.True(SportsRules.Keeps(soon, Now));
        Assert.False(SportsRules.Keeps(far, Now));
        Assert.False(SportsRules.Keeps(old with { State = MatchState.CANCELLED }, Now));

        Assert.Equal(SportsRules.WatchResult.Open, SportsRules.Watch(soon, Now));
        Assert.Equal(SportsRules.WatchResult.TooEarly, SportsRules.Watch(far, Now));
        Assert.Equal(SportsRules.WatchResult.Open, SportsRules.Watch(old, Now, Now - 10_000));
        Assert.Equal(SportsRules.WatchResult.Ended, SportsRules.Watch(old, Now, Now - 60 * 60_000));

        var board = new SportsBoard(
            new Dictionary<string, IReadOnlyList<Match>>(StringComparer.Ordinal)
            {
                ["soccer/eng.1"] = [live, soon, far],
            },
            new Dictionary<string, IReadOnlyList<Match>>(StringComparer.Ordinal),
            new Dictionary<string, MatchSummary>(StringComparer.Ordinal),
            new Dictionary<string, StandingsTable>(StringComparer.Ordinal),
            new Dictionary<string, Ranking>(StringComparer.Ordinal),
            Array.Empty<string>(),
            false,
            Now,
            ["soccer/eng.1"],
            new Dictionary<string, long>(StringComparer.Ordinal) { [live.Key] = Now });

        var pruned = SportsRules.Prune(board, Now);
        Assert.Equal([live.Key, soon.Key], pruned.Matches.Select(match => match.Key).Order().ToArray());
        Assert.Equal([live.Key], pruned.EndedAt.Keys.ToArray());
    }

    [Fact]
    public void HomeRowStartsWithLiveThenUserTeamsThenLeagues()
    {
        var team = new Team("10", "Porto", "Porto");
        var other = new Team("20", "Benfica", "Benfica");
        var third = new Team("30", "Sporting", "Sporting");
        var leagueMatch = Match("soccer/eng.1", "1", other, third) with { StartMs = Now + 20 * 60_000 };
        var teamMatch = Match("soccer/eng.1", "2", team, other) with { StartMs = Now + 40 * 60_000 };
        var liveMatch = Match("soccer/eng.1", "3", other, third) with { State = MatchState.IN };
        var board = Board(leagueMatch, teamMatch, liveMatch);
        var config = new SportsConfig()
            .With(
                leagues: ["soccer/eng.1"],
                teams: [new FollowedTeam(Sport.SOCCER, "10", "Porto", "POR", "soccer/por.1")]);

        var rows = SportsRules.HomeRow(board, config, Now);

        Assert.Equal([liveMatch.Key, teamMatch.Key, leagueMatch.Key], rows.Select(match => match.Key).ToArray());
        Assert.Equal(SportsRules.HomeMaxCards, 12);
    }

    [Fact]
    public void AlertsDiffGoalsAndKickoffOnlyForWantedMatches()
    {
        var config = new SportsConfig().With(
            leagues: ["soccer/eng.1"],
            alerts: new GoalAlerts(
                Enabled: true,
                WhenClosed: false,
                Kinds: [GoalAlertKind.GOALS, GoalAlertKind.KICKOFF_FULL_TIME],
                MyTeams: true,
                FollowedLeagues: true));
        var before = Match("soccer/eng.1") with
        {
            State = MatchState.PRE,
            Competitors = Competitors("1", "0"),
        };
        var after = Match("soccer/eng.1") with
        {
            State = MatchState.IN,
            Competitors = Competitors("2", "0"),
            Events =
            [
                new MatchEvent(MatchEventKind.GOAL, "12", "1", ["Scorer"]),
            ],
        };

        var alerts = SportsRules.Diff(AlertSnapshot.From(before), after, config, "EN-US");

        Assert.Contains(MatchAlertKind.KICKOFF, alerts.Select(alert => alert.Kind));
        Assert.Contains(MatchAlertKind.GOAL, alerts.Select(alert => alert.Kind));
        Assert.Equal("Scorer", alerts.First(alert => alert.Kind == MatchAlertKind.GOAL).Player);
        Assert.Empty(SportsRules.Diff(AlertSnapshot.From(after), after, config, "EN-US"));

        var basketball = after with { Sport = Sport.BASKETBALL };
        Assert.DoesNotContain(
            MatchAlertKind.GOAL,
            SportsRules.Diff(AlertSnapshot.From(before with { Sport = Sport.BASKETBALL }), basketball, config, "EN-US")
                .Select(alert => alert.Kind));
    }

    [Fact]
    public void CalendarNeverRefetchesPastMonthsExceptForPendingPre()
    {
        var today = new DateOnly(2026, 11, 30);
        var past = new DateOnly(2026, 10, 1);
        var future = new DateOnly(2026, 12, 1);
        var saved = Now - 24 * 60 * 60_000;

        Assert.False(SportsRules.CalendarDue(saved, past, today, past, 7, false, nowMs: Now));
        Assert.True(SportsRules.CalendarDue(saved, past, today, past, 7, false, hasPendingPre: true, nowMs: Now));
        Assert.False(SportsRules.CalendarDue(saved, past, today, past, 7, false, true, true, Now));
        Assert.False(SportsRules.CalendarDue(saved, future, today, future, 7, false, nowMs: Now));
        Assert.True(SportsRules.CalendarDue(Now - 8 * 24 * 60 * 60_000, future, today, future, 7, false, nowMs: Now));
        Assert.True(SportsRules.CalendarDue(null, past, today, past, 7, true, nowMs: Now));
    }

    [Fact]
    public void WatchRankingHonoursConfirmedTiersLanguagesAndQuality()
    {
        var config = new SportsConfig().With(minQuality: MinQuality.HD, onlyConfirmed: true);
        var guide = Channel("Guide HD", "Sport HD", "en", 2, WatchTier.GUIDE);
        var likely = Channel("Likely", "Sport", "en", 0, WatchTier.LIKELY);
        var low = Channel("Low", "Sport SD", "pt", 0, WatchTier.EVENT);
        var ranked = SportsRules.RankWatch([guide, likely, low], config, ["EN"]);

        Assert.Equal([guide], ranked);
        Assert.Equal(3, SportsRules.QualityRank("Canal FHD"));
        Assert.True(SportsRules.NameMatches("Sporting CP", "sport ing"));
        Assert.False(SportsRules.NameMatches("Porto", "bar"));
    }

    [Fact]
    public void SportsBackupFactsUseAdditiveSettingsKeysAndIgnoreOtherBlocks()
    {
        var config = new SportsConfig().With(leagues: ["soccer/eng.1"]);
        var facts = SportsBackupFacts.ToFacts(
            new Dictionary<int, SportsConfig> { [7] = config },
            Now,
            "device");

        var fact = Assert.Single(facts);
        Assert.Equal("sportscfg:7", fact.EntityKey);
        Assert.False(fact.Deleted);
        Assert.Equal("device", fact.DeviceId);
        Assert.Equal(Now, fact.UpdatedAtUtcMs);

        var restored = SportsBackupFacts.FromFacts(
        [
            new Fact("core:block:sportsConfigs:8", "{}", Now - 1, "device", false),
            new Fact("other", "{}", Now, "device", false),
            fact,
        ]);
        Assert.Equal(["soccer/eng.1"], restored[7].Leagues);
        Assert.False(restored.ContainsKey(8));
        Assert.Equal("sportscfg:", SportsBackupFacts.Prefix);
        Assert.Equal("sportsConfigs", SportsBackupFacts.LegacyBlock);
    }

    private static Match Match(string leagueKey, string id = "1", Team? home = null, Team? away = null) => new(
        id,
        SportsCatalog.Find(leagueKey)!.Sport,
        SportsCatalog.Find(leagueKey)!.Slug,
        SportsCatalog.Find(leagueKey)!.Name,
        Now + 60 * 60_000,
        MatchState.PRE,
        "Scheduled",
        Competitors(home ?? new Team("1", "Home", "Home"), away ?? new Team("2", "Away", "Away")));

    private static IReadOnlyList<Competitor> Competitors(string homeScore, string awayScore) =>
    [
        new Competitor(new Team("1", "Home", "Home"), true, Score: new Score(homeScore, int.Parse(homeScore))),
        new Competitor(new Team("2", "Away", "Away"), false, Score: new Score(awayScore, int.Parse(awayScore))),
    ];

    private static IReadOnlyList<Competitor> Competitors(Team home, Team away) =>
    [
        new Competitor(home, true),
        new Competitor(away, false),
    ];

    private static SportsBoard Board(params Match[] matches) => new(
        new Dictionary<string, IReadOnlyList<Match>>(StringComparer.Ordinal)
        {
            ["soccer/eng.1"] = matches,
        },
        new Dictionary<string, IReadOnlyList<Match>>(StringComparer.Ordinal),
        new Dictionary<string, MatchSummary>(StringComparer.Ordinal),
        new Dictionary<string, StandingsTable>(StringComparer.Ordinal),
        new Dictionary<string, Ranking>(StringComparer.Ordinal),
        Array.Empty<string>(),
        false,
        Now,
        ["soccer/eng.1"],
        new Dictionary<string, long>(StringComparer.Ordinal));

    private static WatchOption Channel(
        string name,
        string guideTitle,
        string language,
        int quality,
        WatchTier tier) => new(
        new SportsChannel(name, null, language, quality, true, guideTitle),
        tier);
}
