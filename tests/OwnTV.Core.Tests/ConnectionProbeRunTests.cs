using OwnTV.Core.Ports;

namespace OwnTV.Core.Tests;

public sealed class ConnectionProbeRunTests
{
    [Fact]
    public void FourFlowingStreamsStopAtTheCeiling()
    {
        var run = new ConnectionProbeRun();
        for (var i = 0; i < ConnectionProbeRun.MaxStreams; i++)
        {
            Assert.Equal(new ProbeStep.OpenStream(i + 1, 1), run.Next());
            run.Record(ProbeOutcome.Flowing);
        }

        Assert.Equal(
            new ProbeStep.Finished(new ConnectionProbeResult.Limit(4, AtLeast: true)),
            run.Next());
    }

    [Fact]
    public void AStreamGetsTwoDifferentAttemptsBeforeCountingAsAFailure()
    {
        var run = new ConnectionProbeRun();
        run.Record(ProbeOutcome.Flowing);
        Assert.Equal(new ProbeStep.OpenStream(2, 1), run.Next());

        run.Record(ProbeOutcome.NeverStarted);
        Assert.Equal(new ProbeStep.OpenStream(2, 2), run.Next());

        run.Record(ProbeOutcome.EarlierStreamDied);
        Assert.Equal(
            new ProbeStep.Finished(new ConnectionProbeResult.Limit(1, AtLeast: false)),
            run.Next());
    }

    [Fact]
    public void FourFailuresAndNoFlowingStreamsReportUnknown()
    {
        var run = new ConnectionProbeRun();
        for (var i = 0; i < ConnectionProbeRun.AttemptsPerSlot; i++)
        {
            run.Record(ProbeOutcome.NeverStarted);
        }

        Assert.Equal(
            new ProbeStep.Finished(new ConnectionProbeResult.Unknown()),
            run.Next());
    }

    [Fact]
    public void ConfirmTreatsARunWithoutFailuresAsAtLeastTheCeiling()
    {
        var run = new ConnectionProbeRun();
        run.Record(ProbeOutcome.Flowing);
        run.Record(ProbeOutcome.Flowing);

        Assert.Equal(new ConnectionProbeResult.Limit(2, AtLeast: true), run.Confirm());
    }

    [Fact]
    public void ConfirmUsesAFailureAsTheLimitWhenOneWasReached()
    {
        var run = new ConnectionProbeRun();
        run.Record(ProbeOutcome.Flowing);
        run.Record(ProbeOutcome.NeverStarted);
        run.Record(ProbeOutcome.NeverStarted);

        Assert.Equal(new ConnectionProbeResult.Limit(1, AtLeast: false), run.Confirm());
    }

    [Fact]
    public void FinishStopsFurtherStreams()
    {
        var run = new ConnectionProbeRun();
        run.Finish(new ConnectionProbeResult.Unknown());
        run.Record(ProbeOutcome.Flowing);

        Assert.Equal(
            new ProbeStep.Finished(new ConnectionProbeResult.Unknown()),
            run.Next());
    }
}
