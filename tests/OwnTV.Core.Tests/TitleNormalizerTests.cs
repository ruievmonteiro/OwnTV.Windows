namespace OwnTV.Core.Tests;

public sealed class TitleNormalizerTests
{
    [Theory]
    [InlineData("EN| The Movie Name (2021) [HD]", "The Movie Name", 2021)]
    [InlineData("4K-OSN+ - Dune Part Two 2024", "Dune Part Two", 2024)]
    [InlineData("Breaking Bad S05", "Breaking Bad", null)]
    [InlineData("Movie Name FR", "Movie Name", null)]
    [InlineData("Movie Name - CAM", "Movie Name", null)]
    public void Normalize_StripsProviderNoise(string raw, string expected, int? year)
    {
        var normalized = TitleNormalizer.Normalize(raw);

        Assert.Equal(expected, normalized.Query);
        Assert.Equal(year, normalized.Year);
    }

    [Theory]
    [InlineData("Movie 4K", 3)]
    [InlineData("Movie FHD", 2)]
    [InlineData("Movie SD", 1)]
    [InlineData("Movie", 0)]
    public void QualityRank_ReadsProviderTags(string raw, int expected)
    {
        Assert.Equal(expected, TitleNormalizer.QualityRank(raw));
    }
}
