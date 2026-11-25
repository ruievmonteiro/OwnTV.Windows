namespace OwnTV.Core.Tests;

public sealed class TextSearchTests
{
    [Fact]
    public void Matches_IgnoresCaseAndAccents()
    {
        Assert.True(TextSearch.Matches("JORNAL", "Jornal da Noite"));
        Assert.True(TextSearch.Matches("noticias", "Últimas Notícias"));
        Assert.True(TextSearch.Matches("desporto", "Jornal", "Desporto"));
        Assert.False(TextSearch.Matches("inexistente", "Jornal", "Desporto"));
    }

    [Fact]
    public void Matches_EmptyTermMatchesEveryProgramme()
    {
        Assert.True(TextSearch.Matches(null, "Jornal"));
        Assert.True(TextSearch.MatchesFolded(string.Empty, "Jornal"));
        Assert.Equal("noticias", TextSearch.Fold("Notícias"));
    }
}
