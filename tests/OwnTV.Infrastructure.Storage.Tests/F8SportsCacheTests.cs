using System.Text.Json.Nodes;
using OwnTV.Core.Domain;
using OwnTV.Core.Sports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Deterministic Sports cache gate: recorded ESPN data becomes a Core-shaped v3 board, v1 month,
/// config and alert snapshot, while DRM channels stay out of the watch ranking.
/// </summary>
public sealed class F8SportsCacheTests
{
    private static string Fixture(string name) => Path.Combine(
        AppContext.BaseDirectory, "Fixtures", "Sports", name);

    [Fact]
    public async Task RecordedFixturesRoundTripWithoutNetworkOrMigration()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "owntv-f8-" + Guid.NewGuid().ToString("N"));
        try
        {
            var league = SportsCatalog.Find("soccer/ger.1")!;
            var match = EspnSportsSource.ParseScoreboard(
                File.ReadAllText(Fixture("scoreboard_soccer_ger1.json")), league)[0];
            var board = new SportsBoard(
                new Dictionary<string, IReadOnlyList<Match>>(StringComparer.Ordinal)
                {
                    [league.Key] = [match],
                },
                new Dictionary<string, IReadOnlyList<Match>>(StringComparer.Ordinal),
                new Dictionary<string, MatchSummary>(StringComparer.Ordinal),
                new Dictionary<string, StandingsTable>(StringComparer.Ordinal),
                new Dictionary<string, Ranking>(StringComparer.Ordinal),
                ["failing/feed"],
                true,
                1_000,
                [league.Key],
                new Dictionary<string, long>(StringComparer.Ordinal) { [match.Key] = 900 });

            var config = new SportsConfig().With(
                leagues: [league.Key],
                alerts: new GoalAlerts(true, true));
            await new FileSportsConfigStore(root).SaveAsync(7, config, ct);

            var cache = new FileSportsCacheStore(root);
            await cache.SaveBoardAsync(board, ct);
            var month = new CalendarMonth(new DateOnly(2026, 10, 1), [match], 1_000, true, 2_000);
            await cache.SaveMonthAsync(league.Key, month, ct);
            var snapshot = new AlertSnapshot("IN", "2", "1", 0, 0, 1, false);
            await cache.SaveAlertsAsync(new Dictionary<string, AlertSnapshot>(StringComparer.Ordinal)
            {
                [match.Key] = snapshot,
            }, ct);

            var boardJson = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "sports", "board.json")))!.AsObject();
            Assert.Equal(3, boardJson["v"]!.GetValue<int>());
            Assert.DoesNotContain("failing", boardJson);
            Assert.DoesNotContain("paused", boardJson);
            var monthJson = JsonNode.Parse(File.ReadAllText(Path.Combine(
                root, "sports", "calendar", "soccer_ger.1_2026-10.json")))!.AsObject();
            Assert.Equal(1, monthJson["v"]!.GetValue<int>());

            Assert.Equal([league.Key], (await new FileSportsConfigStore(root).LoadAsync(7, ct)).Leagues);
            var loadedBoard = await cache.LoadBoardAsync(ct);
            Assert.Equal(match.Key, Assert.Single(loadedBoard.Today[league.Key]).Key);
            Assert.Equal(match.State, loadedBoard.Today[league.Key][0].State);
            var loadedMonth = await cache.LoadMonthAsync(league.Key, month.Month, ct);
            Assert.NotNull(loadedMonth);
            Assert.Equal(match.Key, Assert.Single(loadedMonth.Matches).Key);
            Assert.Equal(snapshot, (await cache.LoadAlertsAsync(ct))[match.Key]);

            var drm = new SportsChannel("Sky Sport HD", "DE", "de", 2, true, "Live",
                new Channel(new ChannelId(1, "sky"), "Sky", 0, "https://example.test/stream", null, false,
                    DrmScheme: "widevine"));
            var free = new SportsChannel("Sport HD", "DE", "de", 2, true, "Live",
                new Channel(new ChannelId(2, "sport"), "Sport", 0, "https://example.test/free", null, false));
            IReadOnlyList<WatchOption> options =
            [
                new WatchOption(drm, WatchTier.GUIDE),
                new WatchOption(free, WatchTier.LIKELY),
            ];
            IReadOnlyList<WatchOption> expected = [new WatchOption(free, WatchTier.LIKELY)];
            Assert.Equal(expected, SportsRules.RankWatch(options, config, ["DE"]));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
