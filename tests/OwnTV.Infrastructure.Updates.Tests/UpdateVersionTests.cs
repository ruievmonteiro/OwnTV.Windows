using OwnTV.Core.Updates;

namespace OwnTV.Infrastructure.Updates.Tests;

public class UpdateVersionTests
{
    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2", "1.2")]
    [InlineData("1.2.3-beta.1", "1.2.3")]
    [InlineData("v2.0.0+build.7", "2.0.0")]
    public void TryParse_NormalizesTags(string tag, string expected)
    {
        Assert.True(UpdateVersion.TryParse(tag, out var version));
        Assert.Equal(expected, version.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("v1.2.x")]
    public void TryParse_RejectsInvalidTags(string? tag)
    {
        Assert.False(UpdateVersion.TryParse(tag, out _));
    }

    [Fact]
    public void IsNewer_ComparesVersionsAndRejectsInvalidInput()
    {
        Assert.True(UpdateVersion.IsNewer("v0.3.0", "0.2.0"));
        Assert.False(UpdateVersion.IsNewer("0.2.0", "0.2.0"));
        Assert.False(UpdateVersion.IsNewer("0.1.9", "0.2.0"));
        Assert.False(UpdateVersion.IsNewer("bad", "0.2.0"));
    }
}
