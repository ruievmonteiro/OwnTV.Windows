using OwnTV.Core.Playback;

namespace OwnTV.Player.Mpv.Tests;

public class PlaybackSpeedTests
{
    [Fact]
    public void ClampKeepsTheContractRange()
    {
        Assert.Equal(PlaybackSpeed.Default, PlaybackSpeed.Clamp(double.NaN));
        Assert.Equal(PlaybackSpeed.Default, PlaybackSpeed.Clamp(double.PositiveInfinity));
        Assert.Equal(PlaybackSpeed.Min, PlaybackSpeed.Clamp(-1));
        Assert.Equal(PlaybackSpeed.Max, PlaybackSpeed.Clamp(9));
        Assert.Equal(1.25, PlaybackSpeed.Clamp(1.25));
    }

    [Fact]
    public void StepsMoveThroughThePublishedLadder()
    {
        Assert.Equal(1.25, PlaybackSpeed.Step(1.0, 1));
        Assert.Equal(0.75, PlaybackSpeed.Step(1.0, -1));
        Assert.Equal(PlaybackSpeed.Max, PlaybackSpeed.Step(PlaybackSpeed.Max, 1));
        Assert.Equal(PlaybackSpeed.Min, PlaybackSpeed.Step(PlaybackSpeed.Min, -1));
    }

    [Fact]
    public void FormatAndParseUseInvariantNumbers()
    {
        Assert.Equal("1×", PlaybackSpeed.Format(1.0));
        Assert.Equal("1.25×", PlaybackSpeed.Format(1.25));
        Assert.Equal(1.5, PlaybackSpeed.Parse("1.5"));
        Assert.Equal(PlaybackSpeed.Default, PlaybackSpeed.Parse("1,5"));
        Assert.Equal(PlaybackSpeed.Default, PlaybackSpeed.Parse(null));
    }
}
