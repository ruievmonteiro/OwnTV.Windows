namespace OwnTV.Core.Tests;

public sealed class TitleNormalizerTests
{
    [Theory]
    [InlineData("EN| The Movie Name (2021) [HD]", "The Movie Name", 2021)]
    [InlineData("4K-OSN+ - Dune Part Two 2024", "Dune Part Two", 2024)]
    [InlineData("Breaking Bad S05", "Breaking Bad", null)]
    [InlineData("Movie Name FR", "Movie Name", null)]
    [InlineData("Movie Name - CAM", "Movie Name", null)]
    // Core 1.0.73: hyphenated compound pipe/colon tags, guarded so real titles survive.
    [InlineData("AR-ST: ظرف طارق", "ظرف طارق", null)]
    [InlineData("AR-EG: وقت اضافي", "وقت اضافي", null)]
    [InlineData("4K-AR: Avatar the Last Airbender (2024)", "Avatar the Last Airbender", 2024)]
    [InlineData("EN| 4K-OSN+: The Movie (2025)", "The Movie", 2025)]
    [InlineData("Spider-Man: No Way Home (2021)", "Spider-Man: No Way Home", 2021)]
    [InlineData("X-Men: Days of Future Past (2014)", "X-Men: Days of Future Past", 2014)]
    [InlineData("-AR: Something", "AR: Something", null)]
    [InlineData("AR-: Something", "AR-: Something", null)]
    [InlineData("X-MEN: Apocalypse", "X-MEN: Apocalypse", null)]
    [InlineData("EN| X-MEN: Apocalypse (2016)", "X-MEN: Apocalypse", 2016)]
    // Core 1.0.73: dash prefixes with en/em dashes and non-breaking spaces.
    [InlineData("FR – Dune", "Dune", null)]
    [InlineData("FR — Dune", "Dune", null)]
    [InlineData("FR - Dune", "Dune", null)]
    [InlineData("4K – Dune Part Two", "Dune Part Two", null)]
    // Core 1.0.73: trailing other-script translation after a Latin title.
    [InlineData("Red Sonja سونیای سرخ", "Red Sonja", null)]
    [InlineData("Red Sonja 2 سونیای سرخ", "Red Sonja 2", null)]
    [InlineData("Pokémon ポケモン", "Pokémon", null)]
    [InlineData("سونیای سرخ", "سونیای سرخ", null)]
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
