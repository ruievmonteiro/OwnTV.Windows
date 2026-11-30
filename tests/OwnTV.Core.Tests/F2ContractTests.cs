using OwnTV.Core.Domain;
using OwnTV.Core.F2;

namespace OwnTV.Core.Tests;

public class F2ContractTests
{
    private static readonly DateTimeOffset Base = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000L);

    [Fact]
    public void XtreamPathsEncodeOnlyUnsafeCharacters()
    {
        var account = new XtreamAccount("http://panel.example/", "user+tv", "p@ss/word", PreferHls: true);
        Assert.Equal("user+tv", XtreamUrl.PathSegment("user+tv"));
        Assert.Equal("p@ss%2Fword", XtreamUrl.PathSegment("p@ss/word"));
        Assert.Equal("S%C3%A3o%20Canal", XtreamUrl.PathSegment("São Canal"));
        Assert.EndsWith(
            "/live/user+tv/p@ss%2Fword/123.m3u8",
            XtreamUrl.Live(account, "123", hls: account.PreferHls));
    }

    [Fact]
    public void XtreamM3uLinkRecognisesCredentialedGetPhp()
    {
        var link = XtreamM3uLink.Parse(
            "http://panel.example/get.php?username=joao&password=p%2Bss&output=m3u8");
        Assert.NotNull(link);
        Assert.Equal("http://panel.example", link!.Server);
        Assert.Equal("joao", link.Username);
        Assert.Equal("p+ss", link.Password);
        Assert.True(link.PreferHls);
        Assert.Null(XtreamM3uLink.Parse("http://panel.example/live.m3u8"));
    }

    [Fact]
    public void XtreamServerTimeZonePrefersNameAndFallsBackToRoundedClockOffset()
    {
        Assert.Equal("Europe/London", XtreamServerTimeZone.Resolve("Europe/London", "2023-11-14 23:13:20", 1_700_000_000L));
        Assert.Equal("GMT+01:00", XtreamServerTimeZone.Resolve("Mars/Olympus", "2023-11-14 23:13:27", 1_700_000_000L));
        Assert.Equal("GMT-05:00", XtreamServerTimeZone.Resolve(null, "2023-11-14 17:13:20", 1_700_000_000L));
        Assert.Equal("GMT+05:30", XtreamServerTimeZone.Resolve(null, "2023-11-15 03:43:20", 1_700_000_000L));
        Assert.Null(XtreamServerTimeZone.Resolve(null, "yesterday", 1_700_000_000L));
        Assert.Null(XtreamServerTimeZone.Resolve(null, "2023-11-16 22:13:20", 1_700_000_000L));
    }

    [Fact]
    public void GuidePriorityUsesEpgSourcesOrderAndFillsOnlyGaps()
    {
        var rows = new[]
        {
            Row("Film One", -1, 18, 20),
            Row("Late Show", -1, 21, 22),
            Row("Documentary", -2, 20, 21),
            Row("Cartoons", -2, 19, 20),
            Row("Weather", -2, 22, 23),
        };
        var resolved = EpgPriority.Resolve(rows, [-1, -2]);
        Assert.Equal(new[] { "Film One", "Documentary", "Late Show", "Weather" }, resolved.Select(p => p.Title));

        var reversed = EpgPriority.Resolve(rows, [-2, -1]);
        Assert.Equal(new[] { "Cartoons", "Documentary", "Late Show", "Weather" }, reversed.Select(p => p.Title));
    }

    [Fact]
    public void GuidePriorityKeepsHigherFeedCopyOfSameProgramme()
    {
        var rows = new[]
        {
            Row("Evening News", -2, 20.0, 21 + 10d / 60),
            Row("Evening News", -1, 20 + 5d / 60, 21),
        };
        Assert.Equal(-1, Assert.Single(EpgPriority.Resolve(rows, [-1, -2])).SourceId);
    }

    [Fact]
    public void EpgFeedJsonAndMergerKeepLocalIdentityAndDeviceState()
    {
        var feeds = new[]
        {
            new EpgFeed(-1, "Main", "http://a/epg.xml", "ua", 123L),
            new EpgFeed(-2, "Extra", "http://b/epg.xml", null, 456L, "old error"),
        };
        var json = EpgFeedJson.Write(feeds);
        Assert.Contains("\"ua\"", json);
        Assert.Contains("\"at\":123", json);
        Assert.Contains("\"err\":\"old error\"", json);
        Assert.Equal(2, EpgFeedJson.Parse(json).Count);

        var merged = EpgFeedMerger.Merge(
            feeds,
            [
                new EpgFeed(-7, "Renamed", "http://a/epg.xml", "new ua"),
                new EpgFeed(-8, "Fresh", "http://c/epg.xml"),
            ],
            -3);
        Assert.Equal(-1, merged.IdMap[-7]);
        Assert.Equal(-3, merged.IdMap[-8]);
        var main = merged.Feeds.Single(f => f.Id == -1);
        Assert.Equal("Renamed", main.Name);
        Assert.Equal("new ua", main.UserAgent);
        Assert.Equal(123L, main.LastSyncAtMs);
        Assert.Equal(-1, EpgFeedMerger.Move(feeds, -1, up: false)![1].Id);
    }

    [Fact]
    public void ArchiveGuidePlanFillsOnlyFinishedGapsInsideRetention()
    {
        var now = Base.ToUnixTimeMilliseconds();
        var day = 24L * 60 * 60 * 1000;
        var window = ArchiveGuidePlan.WindowStart(now, 7, 7 * day);
        Assert.Equal(now - 7 * day, window);
        Assert.Equal(now - day, ArchiveGuidePlan.WindowStart(now, 0, day));
        Assert.True(ArchiveGuidePlan.Due(null, now));
        Assert.False(ArchiveGuidePlan.Due(now - ArchiveGuidePlan.RefetchMs + 1, now));
        var failedAt = ArchiveGuidePlan.FailedAt(now);
        Assert.False(ArchiveGuidePlan.Due(failedAt, now + ArchiveGuidePlan.RetryMs - 1));
        Assert.True(ArchiveGuidePlan.Due(failedAt, now + ArchiveGuidePlan.RetryMs));

        var listings = new[]
        {
            new XtreamScheduleEntry("Gap", null, window + day, window + 2 * day),
            new XtreamScheduleEntry("Feed", null, window + 3 * day, window + 4 * day),
            new XtreamScheduleEntry("Future", null, now + day, now + 2 * day),
        };
        var filled = ArchiveGuidePlan.ToStore(
            listings,
            [(window + 3 * day, window + 4 * day)],
            window,
            now);
        Assert.Equal("Gap", Assert.Single(filled).Title);
        Assert.Equal(-(1_000_000_000L + 12), ArchiveGuidePlan.StoreId(12));
    }

    [Fact]
    public void CatchupJumpsAndContinueFollowCoreRules()
    {
        var options = CatchupJumps.OptionsFor(3 * 24 * 3600);
        Assert.Equal(9, options.Count);
        Assert.Equal(15 * 60, options[0]);
        Assert.DoesNotContain(3 * 24 * 3600, options);
        Assert.Equal(Base.AddSeconds(-3600), CatchupJumps.InstantFor(3600, Base));
        var nowMs = Base.ToUnixTimeMilliseconds();
        Assert.Equal(CatchupContinue.Next.Live, CatchupContinue.Decide(nowMs - 1000, nowMs + 1000, nowMs));
        Assert.Equal(CatchupContinue.Next.Stop, CatchupContinue.Decide(nowMs + 1000, nowMs + 2000, nowMs));
        Assert.Equal(CatchupContinue.Next.Programme, CatchupContinue.Decide(nowMs - 2000, nowMs - 1000, nowMs));
        Assert.True(CatchupContinue.LiveAfterStall(Base.ToUnixTimeMilliseconds() + 1000, null, Base.ToUnixTimeMilliseconds()));
    }

    [Fact]
    public void ProxyAndNetworkRedactionNeverExposeCredentials()
    {
        var proxy = new ProxyConfig(true, "proxy.example", 8080, "joao", "p+ss/word");
        Assert.Equal("http://joao:p%2Bss%2Fword@proxy.example:8080", proxy.ToUri()!.ToString().TrimEnd('/'));
        Assert.Equal("http://joao:p%2Bss%2Fword@proxy.example:8080", proxy.ToMpvProxy());
        Assert.Equal("http://***@", NetworkRedaction.Redact("http://joao:secret@proxy.example:8080").Split("proxy.example")[0]);
        Assert.DoesNotContain("example", NetworkRedaction.MaskHost("proxy.example"));
    }

    [Fact]
    public void F2BackupFactsRoundTripWithoutChangingSyncContract()
    {
        var snapshot = new F2Snapshot(
            [new F2XtreamSourceSnapshot("IPTV", "http://panel.example", "joao", "p+ss")],
            [new EpgFeed(-1, "Main", "http://a/epg.xml", "ua", 123L)],
            new ProxyConfig(true, "proxy.example", 8080, "joao", "secret"),
            new DnsConfig(true, "1.1.1.1", 53, DohPresets.Cloudflare));
        var facts = F2BackupFacts.ToFacts(snapshot, 42L, "device-a");
        Assert.Equal(4, facts.Count);
        var restored = F2BackupFacts.FromFacts(facts);
        Assert.Equal("IPTV", Assert.Single(restored.XtreamSources).Name);
        Assert.Equal("Main", Assert.Single(restored.EpgFeeds).Name);
        Assert.True(restored.Proxy.Enabled);
        Assert.Equal(DohPresets.Cloudflare, restored.Dns.DohUrl);
    }

    private static Programme Row(string title, long source, double startHour, double stopHour) =>
        new(
            "news.example",
            Base + TimeSpan.FromHours(startHour),
            Base + TimeSpan.FromHours(stopHour),
            title,
            null,
            null,
            source);
}
