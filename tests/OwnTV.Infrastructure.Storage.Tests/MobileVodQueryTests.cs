using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// MobileDatabase VOD reads: categories with counts, list filters/search/orderings/paging,
/// favorites+history special categories, kids/regex visibility, sync-scope gating, episode reads
/// and synced-at stamps. Seeded through <c>MobileVodWriter</c> (the writer the importers feed).
/// </summary>
public sealed class MobileVodQueryTests
{
    [Fact]
    public async Task ListAndCategories_Filter_Search_Order_Paging_Count_Get()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var query = new MobileVodQuery(temp.Database);
        var ct = CancellationToken.None;

        var categories = await query.ListCategoriesAsync(VodKind.Movie, ct: ct);
        Assert.Equal(
            [
                new VodCategoryInfo("Action", "Provider A", 2, false),
                new VodCategoryInfo("Adult Movies", "Provider B", 1, false),
                new VodCategoryInfo("Comedy", "Provider B", 1, false),
            ],
            categories);
        Assert.Equal(
            [new VodCategoryInfo("Drama", "Provider A", 1, false)],
            await query.ListCategoriesAsync(VodKind.Series, ct: ct));

        // Provider order (sort_key over folded names) is the default.
        var provider = await query.ListAsync(new VodFilter(VodKind.Movie), ct);
        Assert.Equal(["Alpha Movie", "Mid Movie", "Secret Movie", "Zulu Movie"], provider.Select(t => t.Name).ToArray());
        var zulu = provider.Single(t => t.Name == "Zulu Movie");
        Assert.Equal("Action", zulu.CategoryName);
        Assert.Equal(new VodKey(sourceId, "movie:z"), zulu.Key);
        Assert.Equal(9.0, zulu.Rating);
        Assert.Equal("mkv", zulu.ContainerExt);

        var byName = await query.ListAsync(new VodFilter(VodKind.Movie, Sort: VodSort.Name), ct);
        Assert.Equal(["Alpha Movie", "Mid Movie", "Secret Movie", "Zulu Movie"], byName.Select(t => t.Name).ToArray());

        var byRating = await query.ListAsync(new VodFilter(VodKind.Movie, Sort: VodSort.Rating), ct);
        Assert.Equal(["Zulu Movie", "Alpha Movie", "Secret Movie", "Mid Movie"], byRating.Select(t => t.Name).ToArray());

        var byAdded = await query.ListAsync(new VodFilter(VodKind.Movie, Sort: VodSort.Added), ct);
        Assert.Equal(["Secret Movie", "Alpha Movie", "Zulu Movie", "Mid Movie"], byAdded.Select(t => t.Name).ToArray());

        // Category + folded search (accent-insensitive) + count parity.
        var action = await query.ListAsync(new VodFilter(VodKind.Movie, Category: "Action"), ct);
        Assert.Equal(2, action.Count);
        var searched = await query.ListAsync(new VodFilter(VodKind.Movie, Search: "ÁLPHA"), ct);
        Assert.Equal(["Alpha Movie"], searched.Select(t => t.Name).ToArray());
        Assert.Equal(4, await query.CountAsync(VodKind.Movie, "", "", ct: ct));
        Assert.Equal(1, await query.CountAsync(VodKind.Movie, "", "alpha", ct: ct));
        Assert.Equal(2, await query.CountAsync(VodKind.Movie, "Action", "", ct: ct));

        // Paging.
        var page = await query.ListAsync(new VodFilter(VodKind.Movie, Offset: 1, Limit: 1), ct);
        Assert.Equal(["Mid Movie"], page.Select(t => t.Name).ToArray());

        // Get by key; unknown key → null.
        var got = await query.GetAsync(new VodKey(sourceId, "movie:a"), ct);
        Assert.Equal("Alpha Movie", got!.Name);
        Assert.Equal(sourceId, got.Key.SourceId);
        Assert.Null(await query.GetAsync(new VodKey(sourceId, "movie:missing"), ct));

        // Regex preview counter reads every category.
        var matching = await query.CountMatchingCategoriesAsync("Action", ct);
        Assert.Equal(new VodFilterCounts(1, 2), matching);
    }

    [Fact]
    public async Task FavoritesAndHistory_SpecialCategories_AreProfileScoped()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database, "P1");
        var otherProfileId = await SeedProfileAsync(temp.Database, "P2");
        var query = new MobileVodQuery(temp.Database);
        var ct = CancellationToken.None;

        await using (var connection = await temp.Database.OpenAsync())
        {
            var movieId = await ScalarAsync(connection, "SELECT id FROM movies WHERE remoteId='movie:a'");
            await using var favorite = connection.Command("""
                INSERT INTO favorites (profileId, mediaType, itemId, addedAt) VALUES ($p, 'MOVIE', $i, 1)
                """).Bind("$p", profileId).Bind("$i", movieId);
            await favorite.ExecuteNonQueryAsync(ct);
            await using var historyCommand = connection.Command("""
                INSERT INTO watch_history (profileId, mediaType, itemId, watchedAt) VALUES ($p, 'MOVIE', $i, 1)
                """).Bind("$p", profileId).Bind("$i", movieId);
            await historyCommand.ExecuteNonQueryAsync(ct);
        }

        var favorites = await query.ListAsync(new VodFilter(VodKind.Movie, Category: VodCategoryKeys.Favorites, ProfileId: profileId), ct);
        Assert.Equal(["Alpha Movie"], favorites.Select(t => t.Name).ToArray());
        var history = await query.ListAsync(new VodFilter(VodKind.Movie, Category: VodCategoryKeys.History, ProfileId: profileId), ct);
        Assert.Equal(["Alpha Movie"], history.Select(t => t.Name).ToArray());

        // Another profile sees neither.
        Assert.Empty(await query.ListAsync(new VodFilter(VodKind.Movie, Category: VodCategoryKeys.Favorites, ProfileId: otherProfileId), ct));
        Assert.Empty(await query.ListAsync(new VodFilter(VodKind.Movie, Category: VodCategoryKeys.History, ProfileId: otherProfileId), ct));
        _ = sourceId;
    }

    [Fact]
    public async Task Visibility_KidsOnly_AndRegex_ExcludeCategories_AndSyncScopeGatesKinds()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var query = new MobileVodQuery(temp.Database);
        var ct = CancellationToken.None;

        // Kids profile: adult-named categories disappear from lists and counts (4 seeded movies → 3 visible).
        var kids = await query.ListAsync(new VodFilter(VodKind.Movie, KidsOnly: true), ct);
        Assert.DoesNotContain(kids, t => t.CategoryName == "Adult Movies");
        Assert.Equal(3, await query.CountAsync(VodKind.Movie, "", "", kidsOnly: true, ct: ct));

        // Regex allowlist applies to VOD category names too.
        await new MobileSourceFilterStore(temp.Database)
            .SaveAsync(new SourceFilterPreferences("Comedy|Drama", ShowHiddenCategories: false), ct);
        var visible = await query.ListAsync(new VodFilter(VodKind.Movie), ct);
        Assert.Equal(["Mid Movie"], visible.Select(t => t.Name).ToArray());
        await new MobileSourceFilterStore(temp.Database)
            .SaveAsync(new SourceFilterPreferences("", ShowHiddenCategories: true), ct);

        // Sync scope off hides that kind entirely.
        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var scope = connection.Command("UPDATE sources SET syncMovies = 0 WHERE id = $id").Bind("$id", sourceId);
            await scope.ExecuteNonQueryAsync(ct);
        }
        Assert.Empty(await query.ListAsync(new VodFilter(VodKind.Movie), ct));
        Assert.NotEmpty(await query.ListAsync(new VodFilter(VodKind.Series), ct));
    }

    [Fact]
    public async Task Episodes_Ordered_AirDateOriginal_SyncedAt_AndGetByNativeId()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var query = new MobileVodQuery(temp.Database);
        var ct = CancellationToken.None;
        var seriesKey = new VodKey(sourceId, "series:1");

        var episodes = await query.ListEpisodesAsync(seriesKey, ct);
        Assert.Equal(["Pilot", "Second"], episodes.Select(e => e.Name).ToArray());
        Assert.Equal("2024-02-29", episodes[0].AirDate); // original string preserved
        Assert.Equal("https://img/ep1.jpg", episodes[0].StillUrl);
        Assert.Equal("mp4", episodes[0].ContainerExt);
        Assert.Equal(seriesKey, episodes[0].SeriesKey);

        Assert.True(await query.GetEpisodesSyncedAtAsync(seriesKey, ct) > 0);

        var episode = await query.GetEpisodeAsync("e:show:1:1", ct);
        Assert.Equal("Pilot", episode!.Name);
        Assert.Equal(seriesKey, episode.SeriesKey);
        Assert.Null(await query.GetEpisodeAsync("e:missing", ct));
    }

    /// <summary>Seeds 4 movies (3 visible categories + 1 adult) and 1 series with 2 episodes.</summary>
    private static async Task<long> SeedAsync(MobileDatabase database)
    {
        // Source row with sync flags on (writer only needs the id).
        var source = await new MobileCatalogSource(database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Provider A", "m3u", "https://example.test/list.m3u", "https://example.test/list.m3u", PreserveProviderConfig: true));
        var writer = new MobileVodWriter(database);
        await writer.UpsertSourceAsync(
            source.Id,
            "Provider A",
            [
                // sort_key = folded name (writer default): alpha < mid < zulu; Provider sort differentiates
                // via distinct providers is theirs — ordering asserted by name sort_key here.
                new VodTitle(new VodKey(source.Id, "movie:z"), VodKind.Movie, "Zulu Movie", "Action", "http://x/z.mkv", Rating: 9, AddedAtMs: 2000, ProviderName: "Provider A", ContainerExt: "mkv"),
                new VodTitle(new VodKey(source.Id, "movie:a"), VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4", Rating: 5, AddedAtMs: 3000, ProviderName: "Provider A", ContainerExt: "mp4"),
                new VodTitle(new VodKey(source.Id, "movie:m"), VodKind.Movie, "Mid Movie", "Comedy", "http://x/m.mp4", Rating: 1, AddedAtMs: 1000, ProviderName: "Provider B"),
                new VodTitle(new VodKey(source.Id, "movie:adult"), VodKind.Movie, "Secret Movie", "Adult Movies", "http://x/adult.mp4", Rating: 3, AddedAtMs: 4000, ProviderName: "Provider B"),
                new VodTitle(new VodKey(source.Id, "series:1"), VodKind.Series, "Show One", "Drama", "", ProviderName: "Provider A"),
            ],
            [
                new VodEpisode("e:show:1:2", new VodKey(source.Id, "series:1"), 1, 2, "Second", "http://x/ep2.mp4", StillUrl: "https://img/ep2.jpg", AirDate: "2024-03-01"),
                new VodEpisode("e:show:1:1", new VodKey(source.Id, "series:1"), 1, 1, "Pilot", "http://x/ep1.mp4", StillUrl: "https://img/ep1.jpg", AirDate: "2024-02-29", ContainerExt: "mp4"),
            ],
            CancellationToken.None,
            prune: false);
        await writer.MarkEpisodesSyncedAsync(new VodKey(source.Id, "series:1"), 1_700_000_000_000);
        return source.Id;
    }

    private static async Task<long> SeedProfileAsync(MobileDatabase database, string name)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES($n,0,0,0,1) RETURNING id")
            .Bind("$n", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }
}
