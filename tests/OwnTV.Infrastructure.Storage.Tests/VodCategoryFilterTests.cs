using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class VodCategoryFilterTests
{
    [Fact]
    public async Task Regex_HidesVodCategoriesWithoutDeletingTitles()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await SeedAsync(temp, ct);
        var store = new SqliteSourceFilterStore(temp.Database);
        await store.SaveAsync(new SourceFilterPreferences(@"\bAction\b"), ct);

        var query = new SqliteVodQuery(temp.Database);
        var titles = await query.ListAsync(new VodFilter(VodKind.Movie, Limit: 100), ct);
        var categories = await query.ListCategoriesAsync(VodKind.Movie, false, ct);
        var count = await query.CountAsync(VodKind.Movie, string.Empty, string.Empty, false, ct);

        Assert.Equal("Keep", Assert.Single(titles).Name);
        Assert.Equal("Action", Assert.Single(categories).Name);
        Assert.Equal(1, count);

        await store.SaveAsync(new SourceFilterPreferences(), ct);
        Assert.Equal(2, (await query.ListAsync(new VodFilter(VodKind.Movie, Limit: 100), ct)).Count);
    }

    [Fact]
    public async Task ShowHiddenCategories_DisablesVodRegex()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await SeedAsync(temp, ct);
        await new SqliteSourceFilterStore(temp.Database).SaveAsync(
            new SourceFilterPreferences(@"\bAction\b", ShowHiddenCategories: true), ct);

        var titles = await new SqliteVodQuery(temp.Database)
            .ListAsync(new VodFilter(VodKind.Movie, Limit: 100), ct);

        Assert.Equal(2, titles.Count);
    }

    [Fact]
    public async Task InvalidRegex_DoesNotFilterVod()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await SeedAsync(temp, ct);
        await new SqliteSourceFilterStore(temp.Database).SaveAsync(
            new SourceFilterPreferences("["), ct);

        var titles = await new SqliteVodQuery(temp.Database)
            .ListAsync(new VodFilter(VodKind.Movie, Limit: 100), ct);

        Assert.Equal(2, titles.Count);
    }

    [Fact]
    public async Task CountMatchingCategories_PreviewsVodCountsForTypedRegex()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await SeedAsync(temp, ct);
        var query = new SqliteVodQuery(temp.Database);

        Assert.Equal(new VodFilterCounts(1, 1),
            await query.CountMatchingCategoriesAsync(@"\bAction\b", ct));
        Assert.Equal(new VodFilterCounts(2, 2),
            await query.CountMatchingCategoriesAsync(null, ct));
        Assert.Equal(new VodFilterCounts(2, 2),
            await query.CountMatchingCategoriesAsync("[", ct));
    }

    [Fact]
    public async Task UpgradedRegex_KeepsPortugueseVodVisible()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Portal", "stalker", null), ct);
        await new SqliteVodWriter(temp.Database).ReplaceSourceAsync(
            source.Id,
            "Portal",
            [new VodTitle(new VodKey(source.Id, "m:1"), VodKind.Movie,
                "Film", "VOD Portuguese", "https://host/m.mp4")],
            [],
            ct);
        await new SqliteSourceFilterStore(temp.Database).SaveAsync(
            new SourceFilterPreferences(@"(?:\bPT\b|\bportugal\b|\bportuguese\b)"), ct);

        var movies = await new SqliteVodQuery(temp.Database)
            .ListAsync(new VodFilter(VodKind.Movie, Limit: 240), ct);

        Assert.Single(movies);
        Assert.Equal("VOD Portuguese", movies[0].CategoryName);
    }

    [Fact]
    public async Task Migration_UpgradesLegacyRegexToIncludePortuguese()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        const string legacy = @"(?:\bPT\b|\bportugal\b)";
        const string upgraded = @"(?:\bPT\b|\bportugal\b|\bportuguese\b)";

        await using (var connection = await temp.Database.OpenAsync(ct))
        {
            await using (var write = connection.CreateCommand())
            {
                write.CommandText = """
                    INSERT INTO settings (key, value) VALUES ('sources.categoryRegex', $regex)
                    ON CONFLICT (key) DO UPDATE SET value = excluded.value;
                    """;
                write.Parameters.AddWithValue("$regex", legacy);
                await write.ExecuteNonQueryAsync(ct);
            }

            await using (var version = connection.CreateCommand())
            {
                version.CommandText = "PRAGMA user_version = 9;";
                await version.ExecuteNonQueryAsync(ct);
            }
        }

        await temp.Database.MigrateAsync(ct);

        var preferences = await new SqliteSourceFilterStore(temp.Database).LoadAsync(ct);
        Assert.Equal(upgraded, preferences.CategoryRegex);
    }

    private static async Task SeedAsync(TempDatabase temp, CancellationToken ct)
    {
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Provider", "vod-test", null), ct);
        await new SqliteVodWriter(temp.Database).ReplaceSourceAsync(
            source.Id,
            "Provider",
            [
                new VodTitle(new VodKey(source.Id, "m:a"), VodKind.Movie, "Keep", "Action", string.Empty),
                new VodTitle(new VodKey(source.Id, "m:b"), VodKind.Movie, "Hide", "Kids", string.Empty)
            ],
            [],
            ct);
    }
}
