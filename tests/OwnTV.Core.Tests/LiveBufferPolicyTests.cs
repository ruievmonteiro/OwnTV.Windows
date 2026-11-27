using OwnTV.Core.Playback;

namespace OwnTV.Core.Tests;

public sealed class LiveBufferPolicyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("balanced")]
    [InlineData("unknown")]
    public void BalancedKeepsTheSafeDesktopPair(string? mode)
    {
        Assert.Equal(new LiveBufferSecs(10, 30), LiveBufferPolicy.Resolve(mode, 8, 0));
    }

    [Fact]
    public void PresetsSetReadaheadAndCacheAlike()
    {
        Assert.Equal(new LiveBufferSecs(2, 2), LiveBufferPolicy.Resolve("low", 8, 0));
        Assert.Equal(new LiveBufferSecs(15, 15), LiveBufferPolicy.Resolve("stable", 8, 0));
    }

    [Fact]
    public void CustomIsClampedAndPrerollRaisesTheFloor()
    {
        Assert.Equal(new LiveBufferSecs(8, 8), LiveBufferPolicy.Resolve("custom", 8, 0));
        Assert.Equal(new LiveBufferSecs(60, 60), LiveBufferPolicy.Resolve("custom", 120, 0));
        Assert.Equal(new LiveBufferSecs(1, 1), LiveBufferPolicy.Resolve("custom", -5, 0));
        Assert.Equal(new LiveBufferSecs(10, 10), LiveBufferPolicy.Resolve("low", 8, 10));
        Assert.Equal(new LiveBufferSecs(12, 12), LiveBufferPolicy.Resolve("custom", 5, 12));
    }

    [Fact]
    public void PrerollIsClamped()
    {
        Assert.Equal(0, LiveBufferPolicy.ClampPreroll(-2));
        Assert.Equal(30, LiveBufferPolicy.ClampPreroll(90));
    }
}
