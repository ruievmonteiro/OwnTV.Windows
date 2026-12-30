using OwnTV.Player.Mpv;

namespace OwnTV.Player.Mpv.Tests;

public class MpvStartLadderTests
{
    [Fact]
    public void PlanIsMpvOnlyAndEndsAfterFourRungs()
    {
        Assert.Equal(
            new[]
            {
                MpvStartRung.Default,
                MpvStartRung.TolerantDemux,
                MpvStartRung.SoftwareDecoder,
                MpvStartRung.ReducedBuffers,
            },
            MpvStartLadder.Plan);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(MpvPlaybackError.Network, false)]
    [InlineData(MpvPlaybackError.Read, false)]
    [InlineData(MpvPlaybackError.NoData, false)]
    [InlineData(MpvPlaybackError.Open, true)]
    [InlineData(MpvPlaybackError.Format, true)]
    [InlineData(MpvPlaybackError.Unsupported, true)]
    public void OnlyLocalOpenFailuresClimbTheLadder(string? error, bool expected)
    {
        Assert.Equal(expected, MpvStartLadder.IsLocalStartFailure(error));
    }

    [Fact]
    public void NextAdvancesOneRungAndStopsAtTheEnd()
    {
        var first = MpvStartLadder.Next(MpvStartRung.Default, MpvPlaybackError.Open);
        Assert.Equal(MpvStartRung.TolerantDemux, first);
        Assert.Equal(MpvStartRung.SoftwareDecoder, MpvStartLadder.Next(first!.Value, MpvPlaybackError.Format));
        Assert.Equal(
            MpvStartRung.ReducedBuffers,
            MpvStartLadder.Next(MpvStartRung.SoftwareDecoder, MpvPlaybackError.Unsupported));
        Assert.Null(MpvStartLadder.Next(MpvStartRung.ReducedBuffers, MpvPlaybackError.Open));
    }

    [Fact]
    public void NetworkErrorsNeverRetry()
    {
        Assert.Null(MpvStartLadder.Next(MpvStartRung.Default, MpvPlaybackError.Network));
    }

    [Fact]
    public void RungOptionsOnlyTouchMpvDecodingAndBuffers()
    {
        Assert.Empty(MpvStartLadder.OptionsFor(MpvStartRung.Default));
        Assert.Contains(("demuxer-lavf-o", "fflags=+discardcorrupt+genpts,err_detect=ignore_err"), MpvStartLadder.OptionsFor(MpvStartRung.TolerantDemux));
        Assert.Contains(("hwdec", "no"), MpvStartLadder.OptionsFor(MpvStartRung.SoftwareDecoder));
        Assert.Contains(("cache-secs", "1"), MpvStartLadder.OptionsFor(MpvStartRung.ReducedBuffers));
    }
}
