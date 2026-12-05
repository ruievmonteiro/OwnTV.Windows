using OwnTV.Application.Vod;
using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class TrendingTests
{
    [Fact]
    public async Task Matcher_MatchesProviderTitlesAndBalancesMediaTypes()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Portal", "vod-test", null), ct);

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

        await new SqliteVodWriter(temp.Database)
            .ReplaceSourceAsync(source.Id, "Portal", titles, [], ct);

        var result = await new TrendingMatcher(new SqliteVodQuery(temp.Database))
            .MatchAsync(candidates, ct);

        Assert.Equal(10, result.Count);
        Assert.Equal(5, result.Count(item => item.Kind == VodKind.Movie));
        Assert.Equal(5, result.Count(item => item.Kind == VodKind.Series));
        Assert.Equal(10, result.Select(item => item.ItemKey).Distinct().Count());
    }

    [Fact]
    public async Task Matcher_RejectsWrongMovieYearButAllowsOneYearSeriesOffset()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Portal", "vod-test", null), ct);

        await new SqliteVodWriter(temp.Database).ReplaceSourceAsync(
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

        var result = await new TrendingMatcher(new SqliteVodQuery(temp.Database)).MatchAsync(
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

    [Fact]
    public async Task Store_RoundTripsSnapshotAndItems()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Portal", "vod-test", null), ct);
        var store = new SqliteTrendingStore(temp.Database);

        await store.SaveAsync(
            new TrendingSnapshot(
                source.Id,
                TrendingSnapshotStatus.Ready,
                "pt-PT",
                1000,
                900,
                2000,
                [
                    new TrendingItem(
                        0, VodKind.Movie, "1:m:1", 42, "Movie", 2020,
                        "poster", "backdrop", "Plot", 8.2, "trailer", null, 7)
                ]),
            ct);

        var loaded = await store.GetAsync(source.Id, ct);

        Assert.NotNull(loaded);
        Assert.Equal(TrendingSnapshotStatus.Ready, loaded.Status);
        Assert.Equal("pt-PT", loaded.Language);
        Assert.Equal(2000, loaded.NextRefreshAtMs);
        var item = Assert.Single(loaded.Items);
        Assert.Equal("1:m:1", item.ItemKey);
        Assert.Equal("trailer", item.TrailerKey);
        Assert.Equal(7, item.TrendingRank);
    }
}
