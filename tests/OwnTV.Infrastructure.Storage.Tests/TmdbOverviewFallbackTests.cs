using System.Text.Json;
using OwnTV.Infrastructure.Catalog;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Core 1.0.73 TMDB overview fallback (TmdbProvider.parseOverview parity): a localized
/// overview wins; otherwise the bundled English translation is used, preferring en-US over
/// the first non-blank English entry. Pure parsing only — no network.
/// </summary>
public sealed class TmdbOverviewFallbackTests
{
    [Fact]
    public void KeepsLocalizedOverviewWhenPresent()
    {
        using var doc = Details(overview: "وصف عربي",
            translations: [Entry("en", "US", "English US overview")]);
        Assert.Equal("وصف عربي", TmdbVodClient.ParseOverview(doc.RootElement));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void FallsBackToEnglishUsWhenLocalizedIsBlank(string? blankOverview)
    {
        using var doc = Details(overview: blankOverview,
        [
            Entry("fr", "FR", "Résumé français"),
            Entry("en", "GB", "English UK overview"),
            Entry("en", "US", "English US overview"),
        ]);
        Assert.Equal("English US overview", TmdbVodClient.ParseOverview(doc.RootElement));
    }

    [Fact]
    public void FallsBackToFirstNonBlankEnglishWhenUsMissingOrBlank()
    {
        using (var doc = Details(overview: "",
                   [Entry("en", "US", "   "), Entry("en", "GB", "English UK overview"), Entry("en", "CA", "English CA overview")]))
        {
            Assert.Equal("English UK overview", TmdbVodClient.ParseOverview(doc.RootElement));
        }

        using (var doc = Details(overview: "",
                   [Entry("en", "GB", ""), Entry("en", "CA", "English CA overview")]))
        {
            Assert.Equal("English CA overview", TmdbVodClient.ParseOverview(doc.RootElement));
        }
    }

    [Fact]
    public void MissingTranslationsOrMissingEnglishReturnsNull()
    {
        using (var doc = Details(overview: "", translations: null))
        {
            Assert.Null(TmdbVodClient.ParseOverview(doc.RootElement));
        }

        using (var doc = Details(overview: "   ",
                   [
                       Entry("fr", "FR", "Résumé français"),
                       Entry("en", "US", null),
                       Entry("en", "GB", ""),
                   ]))
        {
            Assert.Null(TmdbVodClient.ParseOverview(doc.RootElement));
        }
    }

    [Theory]
    [InlineData("ar", true)]
    [InlineData("ar-SA", true)]
    [InlineData("pt", true)]
    [InlineData("en", false)]
    [InlineData("en-US", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void AppendResponseClause_RequestsTranslationsOnlyForNonEnglish(string? baseLang, bool expectTranslations)
    {
        var clause = TmdbVodClient.AppendResponseClauseFor(baseLang);
        Assert.Equal(
            expectTranslations
                ? "credits,external_ids,videos,images,translations"
                : "credits,external_ids,videos,images",
            clause);
    }

    private static JsonDocument Details(string? overview, List<string>? translations)
    {
        var translationsJson = translations is null
            ? "null"
            : "{\"translations\":[" + string.Join(",", translations) + "]}";
        var overviewJson = overview is null ? "null" : JsonSerializer.Serialize(overview);
        var body = "{\"id\":101,\"title\":\"Sample Title\",\"overview\":" + overviewJson +
            ",\"translations\":" + translationsJson + "}";
        return JsonDocument.Parse(body);
    }

    private static string Entry(string lang, string country, string? overview) =>
        "{\"iso_639_1\":" + JsonSerializer.Serialize(lang) +
        ",\"iso_3166_1\":" + JsonSerializer.Serialize(country) +
        ",\"data\":{\"overview\":" + (overview is null ? "null" : JsonSerializer.Serialize(overview)) + "}}";
}
