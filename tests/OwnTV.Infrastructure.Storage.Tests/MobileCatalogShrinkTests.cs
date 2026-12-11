namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class MobileCatalogShrinkTests
{
    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(100, 100, true)] // stored <= min always prunes
    [InlineData(101, 50, true)]  // stale <= half
    [InlineData(101, 51, false)]
    [InlineData(200, 100, true)]
    [InlineData(200, 101, false)]
    public void ShouldPrune_MatchesMobile(int stored, int stale, bool expected) =>
        Assert.Equal(expected, MobileCatalogShrink.ShouldPrune(stored, stale));

    [Fact]
    public void ShouldPrune_ForceOverridesShrinkGuard() =>
        Assert.True(MobileCatalogShrink.ShouldPrune(200, 101, force: true));
}
