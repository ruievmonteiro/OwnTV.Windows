using OwnTV.Core.Playback;

namespace OwnTV.Player.Mpv.Tests;

public class SubtitleStyleTests
{
    [Fact]
    public void DefaultsLeaveTheRendererAlone()
    {
        Assert.Equal(SubtitleStyle.OpacityDefault, SubtitleStyle.ClampOpacity(-1));
        Assert.Equal(SubtitleStyle.OpacityDefault, SubtitleStyle.ClampOpacity(-20));
        Assert.Equal(100, SubtitleStyle.ClampOpacity(140));
        Assert.Equal(20, SubtitleStyle.ClampOpacity(20));
        Assert.Equal("default", SubtitleStyle.NormaliseAnchor("unknown"));
        Assert.Equal("top_left", SubtitleStyle.NormaliseAnchor("TOP_LEFT"));
    }

    [Fact]
    public void AnchorsMapToMpvGeometry()
    {
        Assert.Equal(5, SubtitleStyle.MpvSubPos("top_center"));
        Assert.Equal(100, SubtitleStyle.MpvSubPos("bottom_center"));
        Assert.Equal("left", SubtitleStyle.MpvAlignX("top_left"));
        Assert.Equal("right", SubtitleStyle.MpvAlignX("bottom_right"));
        Assert.Equal("center", SubtitleStyle.MpvAlignX("default"));
    }

    [Fact]
    public void ColoursAreAlwaysArgb()
    {
        Assert.Equal("#FFFFFFFF", SubtitleStyle.MpvColor(null));
        Assert.Equal("#FFFFFFFF", SubtitleStyle.MpvColor("nope"));
        Assert.Equal("#FF00FF00", SubtitleStyle.MpvColor("#00ff00"));
        Assert.Equal("#80000000", SubtitleStyle.MpvColor("#80000000"));
        Assert.Equal("#7F000000", SubtitleStyle.MpvBackColor(50));
        Assert.Equal("#00000000", SubtitleStyle.MpvBackColor(0));
    }

    [Fact]
    public void ScaleIsClampedToTheCanonicalRange()
    {
        Assert.Equal(0.5, SubtitleStyle.MpvScale(10));
        Assert.Equal(2.5, SubtitleStyle.MpvScale(500));
        Assert.Equal(1.25, SubtitleStyle.MpvScale(125));
    }
}
