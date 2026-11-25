namespace OwnTV.Core.Tests;

public sealed class ChannelDisplayNameTests
{
    [Theory]
    [InlineData("Casa e Cozinha FHD PT", "Casa e Cozinha")]
    [InlineData("SIC HD 1080p", "SIC")]
    [InlineData("RTP 1 (HEVC)", "RTP 1")]
    [InlineData("BBC-HD", "BBC")]
    [InlineData("CNN Portugal", "CNN Portugal")]
    [InlineData("HD Player", "HD Player")]
    [InlineData("SIC 7201080p", "SIC 7201080p")]
    [InlineData("SIC EN BR", "SIC")]
    [InlineData("SIC VIP PT", "SIC")]
    [InlineData("HD", "HD")]
    public void Clean_RemovesOnlyTrailingTags(string input, string expected) =>
        Assert.Equal(expected, ChannelDisplayName.Clean(input));

    [Fact]
    public void ShortestClean_PicksShortestVariantAndSkipsEmpty()
    {
        var result = ChannelDisplayName.ShortestClean(
            ["Casa e Cozinha FHD PT", "Casa e Cozinha", "HD", "Casa e Cozinha HEVC PT"]);

        Assert.Equal("Casa e Cozinha", result);
    }

    [Fact]
    public void ShortestClean_TiesUseOrdinalOrder() =>
        Assert.Equal("SIC", ChannelDisplayName.ShortestClean(["ZIC", "SIC HD"]));

    [Fact]
    public void ShortestClean_AllEmptyReturnsEmpty() =>
        Assert.Equal(string.Empty, ChannelDisplayName.ShortestClean(["HD", "FHD", null]));
}
