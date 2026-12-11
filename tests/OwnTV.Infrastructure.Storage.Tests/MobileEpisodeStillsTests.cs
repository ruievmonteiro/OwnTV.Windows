using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class MobileEpisodeStillsTests
{
    [Fact]
    public void KeepOwn_RemovesSharedAndShowArtworkOnly()
    {
        var shared = "https://cdn.test/shared.jpg";
        var showPoster = "https://cdn.test/show.jpg";
        var unique = "https://cdn.test/unique.jpg";
        var episodes = new List<EpisodeEntity>
        {
            new() { Name = "A", StreamUrl = "a", ImageUrl = shared },
            new() { Name = "B", StreamUrl = "b", ImageUrl = shared },
            new() { Name = "C", StreamUrl = "c", ImageUrl = showPoster },
            new() { Name = "D", StreamUrl = "d", ImageUrl = unique },
            new() { Name = "E", StreamUrl = "e" },
        };

        var result = MobileEpisodeStills.KeepOwn(episodes, new HashSet<string>(StringComparer.Ordinal) { showPoster });

        Assert.Null(result[0].ImageUrl); // shared by two episodes
        Assert.Null(result[1].ImageUrl);
        Assert.Null(result[2].ImageUrl); // show art
        Assert.Equal(unique, result[3].ImageUrl);
        Assert.Null(result[4].ImageUrl);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("relative.jpg", null)]
    [InlineData("ftp://x/y.jpg", null)]
    [InlineData(" http://x/y.jpg ", "http://x/y.jpg")]
    [InlineData("HTTPS://x/y.jpg", "HTTPS://x/y.jpg")]
    public void UrlOrNull_TrimsAndOnlyAllowsHttp(string? input, string? expected)
    {
        Assert.Equal(expected, MobileEpisodeStills.UrlOrNull(input));
    }
}
