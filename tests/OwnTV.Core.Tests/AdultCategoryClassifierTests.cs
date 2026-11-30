using OwnTV.Core.Domain;

namespace OwnTV.Core.Tests;

public sealed class AdultCategoryClassifierTests
{
    [Theory]
    [InlineData("Adult", true)]
    [InlineData("Filmes +18", true)]
    [InlineData("Conteúdo Erótico", true)]
    [InlineData("para adultos", true)]
    [InlineData("成人", true)]
    [InlineData("성인", true)]
    [InlineData("Adult Swim", false)]
    [InlineData("Documentaries", false)]
    [InlineData("Comédia", false)]
    public void IsAdult_MatchesCategoriesOnly(string category, bool expected)
    {
        Assert.Equal(expected, AdultCategoryClassifier.IsAdult(category));
    }

    [Fact]
    public void HiddenCategoryIds_OnlyAppliesAdultPolicyToKids()
    {
        var categories = new[]
        {
            new Category(1, 1, "Movies"),
            new Category(2, 1, "Adult"),
        };

        Assert.Empty(AdultCategoryClassifier.HiddenCategoryIds(categories, isKids: false));
        Assert.Equal(new[] { 2L }, AdultCategoryClassifier.HiddenCategoryIds(categories, isKids: true));
        Assert.Equal(new[] { 2L }, AdultCategoryClassifier.HiddenCategoryIds(
            categories, isKids: false, new HashSet<string>(StringComparer.Ordinal) { "Adult" }));
    }

    [Fact]
    public void Allows_BlocksAdultCategoryOnlyForKids()
    {
        Assert.True(AdultCategoryClassifier.Allows(false, "Adult"));
        Assert.False(AdultCategoryClassifier.Allows(true, "Adult"));
        Assert.True(AdultCategoryClassifier.Allows(true, "Kids"));
    }
}
