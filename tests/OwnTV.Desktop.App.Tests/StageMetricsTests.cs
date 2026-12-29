using OwnTV.Desktop.App.Theming;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 3B.2: the single dp-to-DIP conversion (1 dp = 0.6 DIP) and the named
/// adaptive Stage metrics derived from the Android tokens. Pure value tests;
/// no layout or rendering is involved.
/// </summary>
public sealed class StageMetricsTests
{
    [Theory]
    [InlineData(58, 34.8)]   // rail width
    [InlineData(40, 24.0)]   // rail item
    [InlineData(19, 11.4)]   // rail icon
    [InlineData(470, 282.0)] // hero backdrop
    [InlineData(190, 114.0)] // still width
    [InlineData(104, 62.4)]  // poster width
    [InlineData(10, 6.0)]    // card gap
    [InlineData(12, 7.2)]    // still/poster radius
    [InlineData(300, 180.0)] // hero poster art
    [InlineData(84, 50.4)]   // total rail room
    [InlineData(18, 10.8)]   // content side padding
    [InlineData(22, 13.2)]   // row spacing
    [InlineData(0, 0.0)]
    public void Dp_ConvertsWithPointSixFactor(double dp, double expectedDip) =>
        Assert.Equal(expectedDip, StageMetrics.Dp(dp), precision: 3);

    [Fact]
    public void NamedMetrics_MatchAndroidTokens()
    {
        Assert.Equal(34.8, StageMetrics.RailWidthDip, precision: 3);
        Assert.Equal(50.4, StageMetrics.RailRoomDip, precision: 3);
        Assert.Equal(42.0, StageMetrics.RailCompactRoomDip, precision: 3);
        Assert.Equal(24.0, StageMetrics.RailItemSizeDip, precision: 3);
        Assert.Equal(11.4, StageMetrics.RailIconDip, precision: 3);
        Assert.Equal(17.4, StageMetrics.RailGlassRadiusDip, precision: 3);
        Assert.Equal(282.0, StageMetrics.HeroBackdropHeightDip, precision: 3);
        Assert.Equal(180.0, StageMetrics.HeroPosterArtHeightDip, precision: 3);
        Assert.Equal(114.0, StageMetrics.StillWidthDip, precision: 3);
        Assert.Equal(62.4, StageMetrics.PosterWidthDip, precision: 3);
        Assert.Equal(6.0, StageMetrics.CardGapDip, precision: 3);
        Assert.Equal(7.2, StageMetrics.StillRadiusDip, precision: 3);
        Assert.Equal(7.2, StageMetrics.PosterRadiusDip, precision: 3);
        Assert.Equal(10.8, StageMetrics.RowContentPaddingHDip, precision: 3);
        Assert.Equal(13.2, StageMetrics.RowSpacingDip, precision: 3);
    }

    [Fact]
    public void InteractiveTarget_IsIndependentFromVisualSize()
    {
        // The normalized rail glyph (24 DIP) must not shrink the hit/focus area:
        // desktop targets keep an explicit minimum separate from drawn size.
        Assert.True(StageMetrics.MinInteractiveTargetDip >= StageMetrics.RailItemSizeDip);
        Assert.Equal(40.0, StageMetrics.MinInteractiveTargetDip);
    }

    [Fact]
    public void Factor_IsPointSix() =>
        Assert.Equal(0.6, StageMetrics.DpToDipFactor, precision: 10);
}
