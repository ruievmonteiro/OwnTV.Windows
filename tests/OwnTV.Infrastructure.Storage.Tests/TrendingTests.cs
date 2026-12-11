using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// TrendingMatcher over the Mobile VOD query (ported in Wave 7 from the legacy-storage suite;
/// snapshot store round-trips are covered by `MobileUserDataWave3Tests`).
/// </summary>
public sealed class TrendingTests
{
    [Fact]
    public async Task Matcher_MatchesProviderTitlesAndBalancesMediaTypes()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new MobileCatalogSource(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Portal", "m3u", "https://host/list.m3u"), ct);

        var titles = new List<VodTitle>();
        var candidates = new List<TrendingCandidate>();
        for (var i = 0; i < 6; i++)
        {
            titles.Add(new VodTitle(
                new VodKey(source.Id, $"m:{i}"),
                VodKind.Movie,
                $"4K| Movie {i} (2020) [HD]",
                "Movies",
                $"https://host/m{i}.mp4"));
            candidates.Add(new TrendingCandidate(
                100 + i, VodKind.Movie, $"Movie {i}", null, 2020,
                "Plot", null, null, 8.1, 100 - i, i + 1));
        }

        for (var i = 0; i < 6; i++)
        {
            titles.Add(new VodTitle(
                new VodKey(source.Id, $"s:{i}"),
                VodKind.Series,
                $"Show {i} S01",
                "Series",
                string.Empty));
            candidates.Add(new TrendingCandidate(
                200 + i, VodKind.Series, $"Show {i}", null, 2019,
                "Plot", null, null, 8.0, 100 - i, i + 1));
        }

        await new MobileVodWriter(temp.Database)
            .ReplaceSourceAsync(source.Id, "Portal", titles, [], ct);

        var result = await new TrendingMatcher(new MobileVodQuery(temp.Database))
            .MatchAsync(candidates, ct);

        Assert.Equal(10, result.Count);
        Assert.Equal(5, result.Count(item => item.Kind == VodKind.Movie));
        Assert.Equal(5, result.Count(item => item.Kind == VodKind.Series));
        Assert.Equal(10, result.Select(item => item.ItemKey).Distinct().Count());
    }

    [Fact]
    public async Task Matcher_RejectsWrongMovieYearButAllowsOneYearSeriesOffset()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new MobileCatalogSource(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Portal", "m3u", "https://host/list.m3u"), ct);

        await new MobileVodWriter(temp.Database).ReplaceSourceAsync(
            source.Id,
            "Portal",
            [
                new VodTitle(
                    new VodKey(source.Id, "m:old"),
                    VodKind.Movie,
                    "Old Movie",
                    "Movies",
                    "https://host/old.mp4",
                    Year: 2019),
                new VodTitle(
                    new VodKey(source.Id, "s:show"),
                    VodKind.Series,
                    "Show",
                    "Series",
                    string.Empty,
                    Year: 2020)
            ],
            [],
            ct);

        var result = await new TrendingMatcher(new MobileVodQuery(temp.Database)).MatchAsync(
            [
                new TrendingCandidate(
                    1, VodKind.Movie, "Old Movie", null, 2021,
                    null, null, null, 8, 10, 1),
                new TrendingCandidate(
                    2, VodKind.Series, "Show", null, 2019,
                    null, null, null, 8, 9, 2)
            ],
            ct);

        Assert.Equal("Show", Assert.Single(result).Title);
        Assert.Equal(VodKind.Series, result[0].Kind);
    }
}
