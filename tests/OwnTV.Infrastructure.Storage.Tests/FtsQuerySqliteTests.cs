using System.Text;
using Microsoft.Data.Sqlite;
using OwnTV.Core;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// W8-1 integration: <see cref="FtsQuery.Build"/> expressions executed against the real
/// Room v57 FTS4 tables (<c>unicode61</c>, trigger-maintained) of a test
/// <see cref="MobileDatabase"/> via the production Microsoft.Data.Sqlite provider.
/// </summary>
public sealed class FtsQuerySqliteTests
{
    private static readonly string[] Names =
    [
        "Évora TV",                                   // NFC accented
        "Evora Radio",                                // unaccented twin
        "Évora NFD",                        // NFD stored form
        "Spider-Man: No Way Home",
        "100% Live",
        "ABC News HD",
        "Rock OR Roll",
        "NOT News Tonight",
        "Café Central",
    ];

    private static async Task<TempMobileDatabase> SeededAsync()
    {
        var temp = await TempMobileDatabase.CreateAsync();
        var drafts = Names.Select((name, i) =>
            new CatalogChannelDraft($"ch{i}#h", name, "News", $"http://x/{i}", null, false)).ToList();
        await MobileCatalogUnitOfWork.PromoteSourceAsync(
            temp.Database,
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true),
            liveChannels: drafts);
        return temp;
    }

    private static async Task<List<string>> MatchNamesAsync(MobileDatabase db, string userText)
    {
        var expr = FtsQuery.Build(userText);
        Assert.NotNull(expr);
        await using var connection = await db.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name FROM channels
            WHERE id IN (SELECT rowid FROM channels_fts WHERE channels_fts MATCH $fts)
            ORDER BY id
            """;
        command.Parameters.AddWithValue("$fts", expr);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    [Fact]
    public async Task AccentedAndUnaccentedQueries_MatchBothForms_IncludingNfdStoredName()
    {
        using var temp = await SeededAsync();
        // unicode61 folds diacritics on both the indexed side and the query side, and the
        // NFD-stored name indexes to the same token as the NFC one.
        Assert.Equal(3, (await MatchNamesAsync(temp.Database, "Évora")).Count);
        Assert.Equal(3, (await MatchNamesAsync(temp.Database, "Evora")).Count);
        Assert.Equal(3, (await MatchNamesAsync(temp.Database, "ÉVORA")).Count);
        Assert.Single(await MatchNamesAsync(temp.Database, "café"));
        Assert.Single(await MatchNamesAsync(temp.Database, "CAFE"));
    }

    [Fact]
    public async Task NfdQuery_SplitsAtCombiningMark_DocumentedMobileLimitation()
    {
        using var temp = await SeededAsync();
        // Build("E\u0301vora") == "E* vora*": the combining acute is Mn, not \p{L}, so the
        // token stream is E/vora. 'Évora' indexes as the single folded token 'evora', which
        // does not start with 'vora' — the expression is valid MATCH but finds nothing.
        // This reproduces the Kotlin behaviour exactly; no normalization is added.
        Assert.Equal("E* vora*", FtsQuery.Build("Évora"));
        Assert.Empty(await MatchNamesAsync(temp.Database, "Évora"));
    }

    [Fact]
    public async Task MultiTermPrefixAndPunctuation_MatchLikeTheIndexTokens()
    {
        using var temp = await SeededAsync();
        Assert.Single(await MatchNamesAsync(temp.Database, "spider man"));
        Assert.Single(await MatchNamesAsync(temp.Database, "spider ma"));
        Assert.Single(await MatchNamesAsync(temp.Database, "Spider-Man"));
        Assert.Single(await MatchNamesAsync(temp.Database, "100%"));
        Assert.Equal(2, (await MatchNamesAsync(temp.Database, "news")).Count);
    }

    [Fact]
    public async Task UserSuppliedOperators_AreLiteralTerms_NotFtsSyntax()
    {
        using var temp = await SeededAsync();
        // OR as a literal token finds only the name actually containing the token 'or'...
        Assert.Equal(["Rock OR Roll"], await MatchNamesAsync(temp.Database, "rock or"));
        // ...and never widens the search: 'news OR sport' requires all three tokens.
        Assert.Empty(await MatchNamesAsync(temp.Database, "news or sport"));
        Assert.Equal(["NOT News Tonight"], await MatchNamesAsync(temp.Database, "NOT news"));
    }

    [Theory]
    [InlineData("abc\" OR \"1\"=\"1")]
    [InlineData("a\\b%c_d")]
    [InlineData("NEAR(abc def)")]
    [InlineData("\"spider man\"")]
    [InlineData("x)))(((")]
    public async Task HostileInput_AlwaysProducesAcceptedMatchExpression(string userText)
    {
        using var temp = await SeededAsync();
        var expr = FtsQuery.Build(userText);
        Assert.NotNull(expr);
        // Executing must not throw a malformed-MATCH error.
        _ = await MatchNamesAsync(temp.Database, userText);
    }

    [Fact]
    public void StoredNames_FixtureUsesBothNfcAndNfdForms()
    {
        // Guard the fixture itself: row 0 is composed (NFC), row 2 is decomposed (NFD).
        Assert.DoesNotContain('\u0301', Names[0]);
        Assert.Contains('\u0301', Names[2]);
        Assert.Equal(Names[2], Names[2].Normalize(NormalizationForm.FormD));
        Assert.NotEqual(Names[0], Names[0].Normalize(NormalizationForm.FormD));
    }
}
