using OwnTV.Core;

namespace OwnTV.Core.Tests;

/// <summary>
/// Port-parity tests for <see cref="FtsQuery.Build"/> against OwnTV_Core's
/// <c>SearchReader.ftsQuery</c> (SearchFtsQueryTest.kt) plus the W8 audit cases.
/// </summary>
public sealed class FtsQueryTests
{
    [Theory]
    [InlineData("spider man", "spider* man*")]
    [InlineData("spider ma", "spider* ma*")]
    [InlineData("100%", "100*")]
    [InlineData("A_B", "A* B*")]
    [InlineData("Évora", "Évora*")]
    [InlineData("São João", "São* João*")]
    [InlineData("foo-bar", "foo* bar*")]
    [InlineData("O'Brien", "O* Brien*")]
    [InlineData("abc\"", "abc*")]
    [InlineData("a", "a*")]
    [InlineData("a OR b", "a* OR* b*")]
    [InlineData("NOT x", "NOT* x*")]
    [InlineData("NEAR(x y)", "NEAR* x* y*")]
    // Mobile SearchFtsQueryTest cases
    [InlineData("Spider-M", "Spider* M*")]
    [InlineData("Spider-Man", "Spider* Man*")]
    [InlineData("Spider-", "Spider*")]
    [InlineData("Ocean's 11", "Ocean* s* 11*")]
    [InlineData("  harry   pot ", "harry* pot*")]
    [InlineData("Pokémon", "Pokémon*")]
    // supplementary-plane letter (Deseret capital U+10400) stays one token
    [InlineData("𐐀abc", "𐐀abc*")]
    // NFD: the combining acute (U+0301, category Mn) is not \p{L}, so Kotlin and .NET both split there
    [InlineData("Évora", "E* vora*")]
    public void Build_ProducesMobileExpressions(string input, string expected) =>
        Assert.Equal(expected, FtsQuery.Build(input));

    [Theory]
    [InlineData("*")]
    [InlineData("-- !")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("%_\\")]
    [InlineData("\"()\"")]
    public void Build_ReturnsNullWhenNothingTokenizable(string input) =>
        Assert.Null(FtsQuery.Build(input));

    [Fact]
    public void Build_ReturnsNullForNull() => Assert.Null(FtsQuery.Build(null));

    [Theory]
    // Arabic-Indic digits are \p{Nd}; superscript two (U+00B2) is \p{No} and splits (Kotlin parity)
    [InlineData("٣٤٥", "٣٤٥*")]
    [InlineData("x²y", "x* y*")]
    // Cyrillic/Greek letters are \p{L}
    [InlineData("Москва Αθήνα", "Москва* Αθήνα*")]
    // NFD São João: combining tilde (U+0303, Mn) splits; 'o' following it starts a new token
    [InlineData("São João", "Sa* o* Joa* o*")]
    public void Build_UnicodeCategories(string input, string expected) =>
        Assert.Equal(expected, FtsQuery.Build(input));

    [Fact]
    public void Build_OutputContainsOnlyTokensSpacesAndBuilderAsterisks()
    {
        var built = FtsQuery.Build("a OR \"b\" (c-d_e%) f\\g");
        Assert.Equal("a* OR* b* c* d* e* f* g*", built);
        Assert.NotNull(built);
        Assert.DoesNotContain('"', built);
        Assert.DoesNotContain('(', built);
        Assert.DoesNotContain(')', built);
        Assert.DoesNotContain('\\', built);
        Assert.DoesNotContain('%', built);
        Assert.DoesNotContain('_', built);
    }
}
