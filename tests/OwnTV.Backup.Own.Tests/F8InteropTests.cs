using System.Text;
using System.Text.Json;
using OwnTV.Backup.Own;
using OwnTV.Core.F2;
using OwnTV.Core.Ports;
using OwnTV.Core.Sports;

namespace OwnTV.Backup.Own.Tests;

/// <summary>
/// Deterministic cross-feature E2E: Windows facts are written into the Core-shaped v28 backup,
/// travel through the encrypted container, and are read back into the F2/F7 snapshots.
/// </summary>
public sealed class F8InteropTests
{
    private const string WindowsFactsBlock = "windowsFacts";

    private const string SampleJson = """
        {
          "version": 28,
          "sections": ["SETTINGS"],
          "activeProfileId": 7,
          "profiles": [{"id":7,"name":"Principal"}],
          "settings": {"ui_zoom_percent":100},
          "futureBlock": {"nested":{"flag":true}}
        }
        """;

    [Fact]
    public async Task CrossFeatureFactsSurviveBackupSyncAndImport()
    {
        var f2 = F2BackupFacts.ToFacts(
            new F2Snapshot(
                [new F2XtreamSourceSnapshot("IPTV", "http://example.test/playlist.m3u", "user", "secret")],
                Array.Empty<EpgFeed>(),
                new ProxyConfig(),
                new DnsConfig()),
            1_700,
            "pc");
        var sportsConfig = new SportsConfig().With(
            leagues: ["soccer/por.1"],
            teams: [new FollowedTeam(Sport.SOCCER, "10", "Porto", "POR", "soccer/por.1")]);
        var sports = SportsBackupFacts.ToFacts(
            new Dictionary<int, SportsConfig> { [7] = sportsConfig },
            1_701,
            "pc");

        var original = CoreBackupJson.FromJson(Encoding.UTF8.GetBytes(SampleJson));
        var facts = original.Sections[BackupSection.Settings].Facts
            .Concat(f2)
            .Concat(sports)
            .ToArray();
        var payload = original with
        {
            Sections = new Dictionary<BackupSection, SectionData>(original.Sections)
            {
                [BackupSection.Settings] = new SectionData(BackupSection.Settings, facts),
            },
        };

        var json = CoreBackupJson.ToJson(payload);
        using (var document = JsonDocument.Parse(json))
        {
            var root = document.RootElement;
            Assert.Equal(CoreBackupJson.Version, root.GetProperty("version").GetInt32());
            Assert.True(root.GetProperty("futureBlock").GetProperty("nested").GetProperty("flag").GetBoolean());
            Assert.False(root.TryGetProperty(SportsBackupFacts.LegacyBlock, out _));
            var windows = root.GetProperty(WindowsFactsBlock).EnumerateArray()
                .Select(item => item.GetProperty("key").GetString()).ToArray();
            Assert.Contains(F2BackupFacts.XtreamKey, windows);
            Assert.Contains(SportsBackupFacts.Prefix + "7", windows);
        }

        var codec = new OwnBackupPayloadCodec();
        using var stream = new MemoryStream();
        await codec.WriteAsync(payload, stream, "core-72", CancellationToken.None);
        stream.Position = 0;
        var decoded = await codec.ReadAsync(stream, "core-72", CancellationToken.None);

        Assert.Equal(28, decoded.SchemaVersion);
        var restored = decoded.Sections[BackupSection.Settings].Facts;
        var restoredF2 = F2BackupFacts.FromFacts(restored);
        var restoredSports = SportsBackupFacts.FromFacts(restored);

        var xtream = Assert.Single(restoredF2.XtreamSources);
        Assert.Equal("IPTV", xtream.Name);
        Assert.Equal("http://example.test/playlist.m3u", xtream.Url);
        Assert.Equal("secret", xtream.Password);
        var config = restoredSports[7];
        Assert.Equal("soccer/por.1", Assert.Single(config.Leagues));
        Assert.Equal("10", Assert.Single(config.Teams).Id);
    }
}
