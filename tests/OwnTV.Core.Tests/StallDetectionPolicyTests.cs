using OwnTV.Core.Playback;

namespace OwnTV.Core.Tests;

/// <summary>
/// Core 1.0.73 stall-watchdog semantics as a pure predicate: frozen position while playing is
/// a stall after the threshold; pause/seek/initial-load/end never are.
/// </summary>
public sealed class StallDetectionPolicyTests
{
    private const long Now = 100_000;

    private static bool Evaluate(
        bool hasFile = true, bool everPlayed = true, bool isUserPaused = false,
        bool isSeeking = false, bool endReached = false, long? frozenSince = Now - 20_000) =>
        StallDetectionPolicy.IsStalled(hasFile, everPlayed, isUserPaused, isSeeking, endReached, frozenSince, Now);

    [Fact]
    public void FrozenBeyondThreshold_IsStalled()
    {
        Assert.True(Evaluate());
        Assert.True(Evaluate(frozenSince: Now - StallDetectionPolicy.DefaultThresholdMs));
    }

    [Fact]
    public void FrozenBelowThreshold_IsNotYetStalled()
    {
        Assert.False(Evaluate(frozenSince: Now - StallDetectionPolicy.DefaultThresholdMs + 1));
        Assert.False(Evaluate(frozenSince: Now));
    }

    [Fact]
    public void JustAdvanced_IsNeverStalled()
    {
        Assert.False(Evaluate(frozenSince: null));
    }

    [Theory]
    [InlineData(true, false, false, false, false)]   // no file (superseded/closed load)
    [InlineData(false, true, false, false, false)]   // initial loading: never played yet
    [InlineData(false, false, true, false, false)]   // user pause
    [InlineData(false, false, false, true, false)]   // seek/scrub in progress
    [InlineData(false, false, false, false, true)]   // natural end
    public void ExcludedStates_NeverStall(
        bool noFile, bool neverPlayed, bool paused, bool seeking, bool ended)
    {
        // Map each row to its single excluded condition.
        var result = StallDetectionPolicy.IsStalled(
            hasFile: !noFile,
            everPlayed: !neverPlayed,
            isUserPaused: paused,
            isSeeking: seeking,
            endReached: ended,
            frozenSinceMs: Now - 60_000,
            Now);
        Assert.False(result);
    }

    [Fact]
    public void CustomThreshold_IsHonoured()
    {
        Assert.True(StallDetectionPolicy.IsStalled(
            hasFile: true, everPlayed: true, isUserPaused: false, isSeeking: false,
            endReached: false, frozenSinceMs: Now - 600, Now, thresholdMs: 600));
        Assert.False(StallDetectionPolicy.IsStalled(
            hasFile: true, everPlayed: true, isUserPaused: false, isSeeking: false,
            endReached: false, frozenSinceMs: Now - 599, Now, thresholdMs: 600));
    }
}
