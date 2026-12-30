using OwnTV.Core.Playback;

namespace OwnTV.Core.Tests;

/// <summary>Core 1.0.73 LiveResume: a long live pause returns to the live edge, archives never jump.</summary>
public sealed class LiveResumePolicyTests
{
    [Fact]
    public void LongLivePauseGoesBackToTheEdge()
    {
        const long pausedAt = 100_000;
        Assert.True(LiveResumePolicy.BackToLiveEdge(live: true, fromSavedCopy: false, pausedAt, pausedAt + 61_000));
        Assert.False(LiveResumePolicy.BackToLiveEdge(live: true, fromSavedCopy: false, pausedAt, pausedAt + 60_000));
        Assert.False(LiveResumePolicy.BackToLiveEdge(live: true, fromSavedCopy: false, pausedAt, pausedAt + 59_000));
    }

    [Fact]
    public void SavedCopyArchiveAndVodNeverJump()
    {
        const long pausedAt = 100_000;
        var later = pausedAt + 300_000;
        Assert.False(LiveResumePolicy.BackToLiveEdge(live: true, fromSavedCopy: true, pausedAt, later));
        Assert.False(LiveResumePolicy.BackToLiveEdge(live: false, fromSavedCopy: false, pausedAt, later));
    }

    [Fact]
    public void NothingPausedNeverJumps()
    {
        Assert.False(LiveResumePolicy.BackToLiveEdge(live: true, fromSavedCopy: false, 0, 300_000));
    }
}
