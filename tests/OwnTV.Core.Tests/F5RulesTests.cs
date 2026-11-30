using OwnTV.Core.Download;
using OwnTV.Core.Domain;
using OwnTV.Core.Playback;
using OwnTV.Core.Ports;
using OwnTV.Core.Recording;
using OwnTV.Core.Reminder;

namespace OwnTV.Core.Tests;

public sealed class F5RulesTests
{
    [Fact]
    public void ConnectionRampStopsWhenAnExtraConnectionStopsHelping()
    {
        var ramp = new ConnectionRamp();

        Assert.True(ramp.ShouldAdd(1, 8, 100));
        Assert.True(ramp.ShouldAdd(2, 8, 110));
        Assert.False(ramp.ShouldAdd(3, 8, 115));
        Assert.False(ramp.ShouldAdd(3, 8, 1_000));
    }

    [Fact]
    public void ConnectionRampNeverExceedsEitherCap()
    {
        Assert.False(new ConnectionRamp().ShouldAdd(8, 8, 1_000));
        Assert.False(new ConnectionRamp().ShouldAdd(3, 2, 1_000));
        Assert.False(new ConnectionRamp().ShouldAdd(0, 8, 1_000));
    }

    [Fact]
    public void TransferRateUsesASlidingWindowAndComputesEta()
    {
        var rate = new TransferRate(1_000);

        Assert.Null(rate.Sample(0, 0));
        Assert.Equal(1_000, rate.Sample(1_000, 1_000));
        Assert.Equal(1_000, rate.Sample(2_000, 2_000));
        Assert.Equal(2, TransferRate.EtaSeconds(2_000, 1_000));
        Assert.Null(TransferRate.EtaSeconds(2_000, 0));
        Assert.Null(TransferRate.EtaSeconds(0, 1_000));
    }

    [Fact]
    public void DownloadPolicyRespectsProviderCeilingsAndBackoff()
    {
        Assert.Equal(4, DownloadPolicy.EffectiveCap(8, 4));
        Assert.Equal(2, DownloadPolicy.EffectiveCap(2, 8));
        Assert.Equal(1, DownloadPolicy.EffectiveCap(0, 0));
        Assert.True(DownloadPolicy.IsProviderRefusal(429));
        Assert.True(DownloadPolicy.IsProviderRefusal(458));
        Assert.Equal(30, DownloadPolicy.BackoffSeconds(458, null));
        Assert.Equal(12, DownloadPolicy.BackoffSeconds(429, 12));
        Assert.Equal(0, DownloadPolicy.BackoffSeconds(500, 12));
    }

    [Fact]
    public void RecordingRulesRefuseDrmAndShortCaptures()
    {
        Assert.True(RecordingRules.CanCapture(DrmScheme.None));
        Assert.False(RecordingRules.CanCapture(DrmScheme.Widevine));
        Assert.False(RecordingRules.HasEnoughSpace(RecordingRules.ReserveBytes));
        Assert.True(RecordingRules.HasEnoughSpace(RecordingRules.ReserveBytes + 1));
        Assert.False(RecordingRules.IsUsable(RecordingRules.MinimumBytes - 1));
        Assert.True(RecordingRules.IsUsable(RecordingRules.MinimumBytes));
        Assert.True(RecordingRules.ShouldStop(500, 500));
        Assert.False(RecordingRules.ShouldStop(499, 500));
    }

    [Fact]
    public void ReminderDueFiresBeforeTheProgrammeButNeverForCaptures()
    {
        var now = 1_700_000_000_000L;
        var reminder = Schedule(1, now + 300_000, now + 600_000, false, 5);
        var capture = Schedule(2, now + 300_000, now + 600_000, true, 5);

        Assert.Equal(now, ReminderSchedule.WakeAtFor(reminder, now));
        Assert.Equal([reminder], ReminderSchedule.Due([reminder, capture], now));
        Assert.Null(ReminderSchedule.WakeAtFor(reminder with { EndUtcMs = now }, now));
        Assert.Equal([0, 1, 5], ReminderSchedule.LeadChoices);
        Assert.Equal(5, ReminderSchedule.NormalizeLead(4));
        Assert.Equal(1, ReminderSchedule.NormalizeLead(2));
    }

    [Fact]
    public void EpisodeOrderPutsSpecialsAfterRegularSeasons()
    {
        var key = new VodKey(1, "s:1");
        var episodes = new[]
        {
            Episode(key, "s1", 1, 2),
            Episode(key, "s0b", 0, 9),
            Episode(key, "s2", 2, 1),
            Episode(key, "s0a", 0, 1),
        };

        var sorted = EpisodeOrder.Sort(episodes);
        Assert.Equal(["s1", "s2", "s0a", "s0b"], sorted.Select(episode => episode.NativeId));
        Assert.Equal(1, EpisodeOrder.OpeningSeason([0, 2, 1]));
        Assert.Equal(2, EpisodeOrder.NextSeason([0, 2, 1], 1));
        Assert.Null(EpisodeOrder.NextSeason([0], 0));
        Assert.True(EpisodeOrder.IsSpecial(sorted[2]));
    }

    private static RecordingSchedule Schedule(
        long id,
        long startUtcMs,
        long endUtcMs,
        bool capture,
        int leadMinutes) => new(
        id, "1:42", "Canal 1", "Jornal", startUtcMs, endUtcMs, null, 0, capture, leadMinutes);

    private static VodEpisode Episode(VodKey key, string nativeId, int season, int episode) => new(
        nativeId, key, season, episode, nativeId, "https://example.test/" + nativeId);
}
