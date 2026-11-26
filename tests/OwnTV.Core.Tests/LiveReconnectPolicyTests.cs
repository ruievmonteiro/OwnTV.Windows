using OwnTV.Core.Playback;

namespace OwnTV.Core.Tests;

public sealed class LiveReconnectPolicyTests
{
    [Fact]
    public void DelaysWidenAndCapAtEightAttempts()
    {
        long now = 0;
        var policy = new LiveReconnectPolicy(() => now);
        var delays = new List<TimeSpan>();

        for (var i = 0; i < LiveReconnectPolicy.MaxAttempts; i++)
        {
            var decision = policy.NoteFailure();
            Assert.True(decision.ShouldReconnect);
            delays.Add(decision.Delay);
            now += 1_000;
        }

        Assert.Equal(
            new[]
            {
                TimeSpan.FromMilliseconds(1_500),
                TimeSpan.FromMilliseconds(3_000),
                TimeSpan.FromMilliseconds(6_000),
                TimeSpan.FromMilliseconds(10_000),
                TimeSpan.FromMilliseconds(15_000),
                TimeSpan.FromMilliseconds(15_000),
                TimeSpan.FromMilliseconds(15_000),
                TimeSpan.FromMilliseconds(15_000),
            },
            delays);

        var exhausted = policy.NoteFailure();
        Assert.False(exhausted.ShouldReconnect);
        Assert.Equal(LiveReconnectStop.Attempts, exhausted.Stop);
    }

    [Fact]
    public void SixtySecondsOfPictureRefreshesTheBudget()
    {
        long now = 0;
        var policy = new LiveReconnectPolicy(() => now);

        Assert.Equal(TimeSpan.FromMilliseconds(1_500), policy.NoteFailure().Delay);
        now += 1_000;
        policy.NotePlaying();
        now += 60_000;
        policy.NotePlaying();
        now += 1_000;

        var decision = policy.NoteFailure();
        Assert.True(decision.ShouldReconnect);
        Assert.Equal(TimeSpan.FromMilliseconds(1_500), decision.Delay);
    }

    [Fact]
    public void TwoMinutesOfFailuresStopBeforeTheAttemptCeiling()
    {
        long now = 0;
        var policy = new LiveReconnectPolicy(() => now);

        Assert.True(policy.NoteFailure().ShouldReconnect);
        now += 121_000;

        var decision = policy.NoteFailure();
        Assert.False(decision.ShouldReconnect);
        Assert.Equal(LiveReconnectStop.Budget, decision.Stop);
    }

    [Fact]
    public void NoticeIsDueOnlyAfterTenSecondsOfStall()
    {
        long now = 0;
        var policy = new LiveReconnectPolicy(() => now);
        policy.NoteFailure();

        now += 9_999;
        Assert.False(policy.NoticeDue());
        now += 1;
        Assert.True(policy.NoticeDue());

        policy.NotePlaying();
        Assert.False(policy.NoticeDue());
    }
}
