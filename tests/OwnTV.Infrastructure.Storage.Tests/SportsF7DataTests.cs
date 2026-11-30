using System.Text.Json.Nodes;
using OwnTV.Core.Domain;
using OwnTV.Core.Sports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// F7 data contracts against the recorded ESPN answers and Core's compact Sports cache shape.
/// </summary>
public sealed class SportsF7DataTests
{
    private static string Fixture(string name) => Path.Combine(
        AppContext.BaseDirectory, "Fixtures", "Sports", name);

    [Fact]
    public void SoccerScoreboardParsesScoresDetailsBroadcastersAndKeys()
    {
        var league = SportsCatalog.Find("soccer/ger.1")!;
        var matches = EspnSportsSource.ParseScoreboard(File.ReadAllText(Fixture("scoreboard_soccer_ger1.json")), league);

        Assert.Equal(4, matches.Count);
        var full = Assert.Single(matches, match => match.Id == "401884774");
        Assert.Equal(MatchState.POST, full.State);
        Assert.Equal("German Bundesliga", full.LeagueName);
        Assert.Equal("FC Cologne", full.Home!.Name);
        Assert.Equal("Cologne", full.Home.ShortName);
        Assert.Equal("KOE", full.Home.Abbreviation);
        Assert.Equal(2, full.Competitors[0].Score!.Value);
        Assert.Equal(1, full.Competitors[1].Score!.Value);
        Assert.True(full.Competitors[0].Winner);
        Assert.Equal("FT", full.StatusText);
        Assert.Equal("soccer/ger.1#401884774", full.Key);
        Assert.Equal(
            "https://a.espncdn.com/combiner/i?img=/i/teamlogos/soccer/500/122.png&w=96&h=96",
            full.Home.LogoUrl);

        Assert.Equal(7, full.Events!.Count);
        var goal = Assert.Single(full.Events, item => item.Minute == "26'" && item.Kind == MatchEventKind.GOAL);
        Assert.NotEmpty(goal.Players!);

        var upcoming = Assert.Single(matches, match => match.Id == "401884770");
        Assert.Equal(MatchState.PRE, upcoming.State);
        Assert.Contains(upcoming.Broadcasts!, broadcast => broadcast.Name == "Peacock" && broadcast.Market == "national");
        Assert.Equal(MatchState.PRE, Assert.Single(matches, match => match.Id == "900000002").State);
    }

    [Fact]
    public void CricketHeaderReadsEventScoresOversAndSeries()
    {
        var matches = EspnSportsSource.ParseCricketHeader(File.ReadAllText(Fixture("header_cricket.json")));

        Assert.Equal(9, matches.Count);
        Assert.All(matches, match =>
        {
            Assert.Equal(Sport.CRICKET, match.Sport);
            Assert.Equal("cricket/all", match.LeagueKey);
        });
        var done = matches[0];
        Assert.Equal("22804", done.LeagueSlug);
        Assert.Equal("T20 Spring Challenge", done.LeagueName);
        Assert.Equal(MatchState.POST, done.State);
        Assert.Equal("14.1", done.Clock!.Overs);
        Assert.Equal("Heat won by 6 wkts (35b rem)", done.StatusText);
        var heat = Assert.Single(done.Competitors, competitor => competitor.Team.Name == "Brisbane Heat Women");
        Assert.Equal("86/4", heat.Score!.Text);
        Assert.Equal(86, heat.Score.Value);
        Assert.True(heat.Winner);
        Assert.Equal(4, matches.Count(match => match.State == MatchState.IN));
        Assert.Equal(4, matches.Count(match => match.State == MatchState.PRE));

        var notStarted = matches[^1];
        Assert.All(notStarted.Competitors, competitor => Assert.Null(competitor.Score));
    }

    [Fact]
    public void SoccerSummaryKeepsTimelineStatsAndLineups()
    {
        var league = SportsCatalog.Find("soccer/ger.1")!;
        var board = EspnSportsSource.ParseScoreboard(File.ReadAllText(Fixture("scoreboard_soccer_ger1.json")), league);
        var match = Assert.Single(board, item => item.Id == "401884774");
        var summary = EspnSportsSource.ParseSummary(match, File.ReadAllText(Fixture("summary_soccer_ger1.json")));

        Assert.NotNull(summary);
        Assert.Equal(match.Title, summary.Match.Title);
        Assert.Equal(2, summary.Match.Competitors[0].Score!.Value);
        Assert.Equal(3, summary.Timeline.Count(item => item.Kind == MatchEventKind.GOAL));
        Assert.Equal(10, summary.Timeline.Count(item => item.Kind == MatchEventKind.SUBSTITUTION));
        Assert.Equal(MatchEventKind.KICKOFF, summary.Timeline[0].Kind);
        Assert.Equal(MatchEventKind.FULL_TIME, summary.Timeline[^1].Kind);
        var possession = Assert.Single(summary.Stats, item => item.Name == "possessionPct");
        Assert.Equal("47.6", possession.Home);
        Assert.Equal(2, summary.Lineups.Count);
        Assert.All(summary.Lineups, lineup => Assert.Equal(11, lineup.Starters!.Count));
    }

    [Fact]
    public void CricketSummaryRefreshesScoreOversAndStatus()
    {
        var header = EspnSportsSource.ParseCricketHeader(File.ReadAllText(Fixture("header_cricket.json")));
        var match = header[0] with { Id = "1555117", LeagueSlug = "10931" };
        var summary = EspnSportsSource.ParseSummary(match, File.ReadAllText(Fixture("summary_cricket.json")));

        Assert.NotNull(summary);
        var bangladesh = Assert.Single(summary.Match.Competitors, item => item.Team.Name == "Bangladesh");
        Assert.Equal("87/3", bangladesh.Score!.Text);
        Assert.Equal(87, bangladesh.Score.Value);
        Assert.Equal("271/8", Assert.Single(summary.Match.Competitors, item => item.Team.Name == "Zimbabwe").Score!.Text);
        Assert.Equal("14", summary.Match.Clock!.Overs);
        Assert.Equal(MatchState.IN, summary.Match.State);
        Assert.Equal("Bangladesh require 185 runs", summary.Match.StatusText);
    }

    [Fact]
    public async Task BoardAndCalendarSurviveCoreShapedFileRoundTrip()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "owntv-f7-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileSportsCacheStore(root);
            var league = SportsCatalog.Find("soccer/ger.1")!;
            var matches = EspnSportsSource.ParseScoreboard(File.ReadAllText(Fixture("scoreboard_soccer_ger1.json")), league);
            var match = matches[0] with { Title = "FC Cologne at Gladbach", Venue = "Stadion, Cologne, Germany" };
            var board = new SportsBoard(
                new Dictionary<string, IReadOnlyList<Match>>(StringComparer.Ordinal) { [league.Key] = [match] },
                new Dictionary<string, IReadOnlyList<Match>>(StringComparer.Ordinal),
                new Dictionary<string, MatchSummary>(StringComparer.Ordinal),
                new Dictionary<string, StandingsTable>(StringComparer.Ordinal),
                new Dictionary<string, Ranking>(StringComparer.Ordinal),
                ["failing/feed"],
                true,
                1_000,
                [league.Key],
                new Dictionary<string, long>(StringComparer.Ordinal) { [match.Key] = 900 });
            await store.SaveBoardAsync(board, ct);

            var rootJson = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "sports", "board.json")))!.AsObject();
            Assert.Equal(3, rootJson["v"]!.GetValue<int>());
            Assert.DoesNotContain("failing", rootJson);
            Assert.DoesNotContain("paused", rootJson);

            var loaded = await store.LoadBoardAsync(ct);
            Assert.False(loaded.Paused);
            Assert.Empty(loaded.Failing);
            Assert.Single(board.Failing);
            Assert.Equal(board.RebuiltAtMs, loaded.RebuiltAtMs);
            Assert.Equal(board.BuiltFor, loaded.BuiltFor);
            Assert.Equal(board.EndedAt, loaded.EndedAt);
            var reloaded = Assert.Single(loaded.Today["soccer/ger.1"]);
            Assert.Equal(match.Key, reloaded.Key);
            Assert.Equal(match.Title, reloaded.Title);
            Assert.Equal(match.Venue, reloaded.Venue);
            Assert.Equal(match.StartMs, reloaded.StartMs);
            Assert.Equal(match.State, reloaded.State);
            Assert.Equal(match.Competitors.Count, reloaded.Competitors.Count);
            Assert.Equal(match.Events!.Count, reloaded.Events!.Count);

            var month = new CalendarMonth(new DateOnly(2026, 10, 1), [match], 1_000, true, 2_000);
            await store.SaveMonthAsync(league.Key, month, ct);
            var loadedMonth = await store.LoadMonthAsync(league.Key, month.Month, ct);
            Assert.NotNull(loadedMonth);
            Assert.Equal(month.Month, loadedMonth.Month);
            Assert.Equal(month.SeasonStartMs, loadedMonth.SeasonStartMs);
            Assert.Equal(month.SavedAtMs, loadedMonth.SavedAtMs);
            Assert.True(loadedMonth.IsReady);
            Assert.Equal(match.Key, Assert.Single(loadedMonth.Matches).Key);
            Assert.True(File.Exists(Path.Combine(root, "sports", "calendar", "soccer_ger.1_2026-10.json")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ConfigAndAlertsStoresRoundTrip()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "owntv-f7-" + Guid.NewGuid().ToString("N"));
        try
        {
            var configStore = new FileSportsConfigStore(root);
            var config = new SportsConfig().With(
                leagues: ["soccer/eng.1"],
                teams: [new FollowedTeam(Sport.SOCCER, "10", "Porto", "POR", "soccer/por.1")]);
            await configStore.SaveAsync(7, config, ct);
            var saved = await configStore.LoadAsync(7, ct);
            Assert.Equal(["soccer/eng.1"], saved.Leagues);
            Assert.Equal("10", Assert.Single(saved.Teams).Id);
            Assert.Equal(config.MinQuality, saved.MinQuality);
            Assert.Equal(config.ReminderLeadMinutes, saved.ReminderLeadMinutes);
            Assert.Empty((await configStore.LoadAsync(8, ct)).Leagues);

            var cache = new FileSportsCacheStore(root);
            var snapshot = new AlertSnapshot("IN", "2", "1", 0, 0, 1, false);
            await cache.SaveAlertsAsync(new Dictionary<string, AlertSnapshot>(StringComparer.Ordinal)
            {
                ["soccer/eng.1#42"] = snapshot,
            }, ct);
            var alerts = await cache.LoadAlertsAsync(ct);
            Assert.Equal(snapshot, alerts["soccer/eng.1#42"]);
            var alertsJson = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "sports", "alerts.json")))!.AsObject();
            Assert.NotNull(alertsJson["at"]);
            Assert.NotNull(alertsJson["s"]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ForeignCacheVersionsAreIgnored()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "owntv-f7-" + Guid.NewGuid().ToString("N"));
        try
        {
            var directory = Path.Combine(root, "sports");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "board.json"), "{\"v\":1,\"today\":{}}");
            Assert.Equal(SportsBoard.Empty, await new FileSportsCacheStore(root).LoadBoardAsync(ct));

            File.WriteAllText(Path.Combine(directory, "board.json"), "not json");
            Assert.Equal(SportsBoard.Empty, await new FileSportsCacheStore(root).LoadBoardAsync(ct));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void WatchRankingRefusesDrmChannels()
    {
        var config = new SportsConfig();
        var drm = new SportsChannel("Sky Sport HD", "DE", "de", 2, true, "Live",
            new Channel(new ChannelId(1, "sky"), "Sky", 0, "https://example.test/stream", null, false, DrmScheme: "widevine"));
        var free = new SportsChannel("Sport HD", "DE", "de", 2, true, "Live",
            new Channel(new ChannelId(2, "sport"), "Sport", 0, "https://example.test/free", null, false));
        IReadOnlyList<WatchOption> options =
        [
            new WatchOption(drm, WatchTier.GUIDE),
            new WatchOption(free, WatchTier.LIKELY),
        ];
        var ranked = SportsRules.RankWatch(options, config, ["DE"]);

        IReadOnlyList<WatchOption> expected = [new WatchOption(free, WatchTier.LIKELY)];
        Assert.Equal(expected, ranked);
    }
}
