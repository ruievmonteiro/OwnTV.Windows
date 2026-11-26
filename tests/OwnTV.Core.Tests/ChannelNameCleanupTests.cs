using OwnTV.Core.Domain;

namespace OwnTV.Core.Tests;

public sealed class ChannelNameCleanupTests
{
    private static readonly ChannelNameCleanupSettings On = new(true);

    [Theory]
    [InlineData("UK| News One HD", "News One")]
    [InlineData("DE: Sky Cinema Premieren FHD", "Sky Cinema Premieren")]
    [InlineData("[US] ESPN 4K", "ESPN")]
    [InlineData("(IT) DAZN 1 [HEVC]", "DAZN 1")]
    [InlineData("|UK| Sky Sports [HD]", "Sky Sports")]
    [InlineData("CNN FHD HEVC", "CNN")]
    [InlineData("VIP: News", "VIP: News")]
    [InlineData("4K Nature Channel", "4K Nature Channel")]
    [InlineData("Channel 720", "Channel 720")]
    [InlineData("DE| HD", "DE| HD")]
    [InlineData("CNN Portugal", "CNN Portugal")]
    public void Clean_AppliesMobileRules(string input, string expected) =>
        Assert.Equal(expected, ChannelNameCleanup.Clean(input, On));

    [Fact]
    public void Clean_RemovesUsersWordsOnlyAtTheEdges()
    {
        var settings = new ChannelNameCleanupSettings(true, "Promo; Extra");

        Assert.Equal("CNN", ChannelNameCleanup.Clean("Promo | CNN HD", settings));
        Assert.Equal("News One", ChannelNameCleanup.Clean("News One Extra", settings));
        Assert.Equal("News Extra One",
            ChannelNameCleanup.Clean("News Extra One", settings with { Strip = "Extra" }));
    }

    [Fact]
    public void Clean_LeavesNamesAloneWhenDisabled() =>
        Assert.Equal("UK| News One HD",
            ChannelNameCleanup.Clean("UK| News One HD", ChannelNameCleanupSettings.Default));
}
