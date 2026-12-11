using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Coordinated Wave-3 anticipation: every write made through the Mobile user-data stores is read
/// back by the Mobile Catalog queries from the same MobileDatabase — favorites/history through
/// Room tables, hidden/locked/progress/metadata through the windows_vod_* tables (migration v3).
/// </summary>
public sealed class MobileVodLibraryStoreTests
{
    [Fact]
    public async Task Favorites_History_Hidden_Locked_WriteThroughStore_ReadThroughQuery()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var store = new MobileVodLibraryStore(temp.Database);
        var query = new MobileVodQuery(temp.Database);
        var ct = CancellationToken.None;
        var movieKey = new VodKey(sourceId, "movie:1");
        var secretKey = new VodKey(sourceId, "movie:2");

        // Favorites: write via store → query special category + store list agree.
        await store.SetFavoriteAsync(profileId, VodKind.Movie, movieKey.Value, favorite: true, ct);
        Assert.Contains(movieKey.Value, await store.ListFavoritesAsync(profileId, VodKind.Movie, ct));
        Assert.Equal(["Alpha Movie"],
            (await query.ListAsync(new VodFilter(VodKind.Movie, Category: VodCategoryKeys.Favorites, ProfileId: profileId), ct))
            .Select(t => t.Name).ToArray());

        // History: record via store → query special category + store list agree.
        await store.RecordHistoryAsync(profileId, VodKind.Movie, movieKey.Value, ct);
        Assert.Equal([movieKey.Value], await store.ListHistoryAsync(profileId, VodKind.Movie, 100, ct));
        Assert.Equal(["Alpha Movie"],
            (await query.ListAsync(new VodFilter(VodKind.Movie, Category: VodCategoryKeys.History, ProfileId: profileId), ct))
            .Select(t => t.Name).ToArray());

        // Unfavorite/remove: both views empty again.
        await store.SetFavoriteAsync(profileId, VodKind.Movie, movieKey.Value, favorite: false, ct);
        Assert.Empty(await store.ListFavoritesAsync(profileId, VodKind.Movie, ct));
        Assert.Empty(await query.ListAsync(new VodFilter(VodKind.Movie, Category: VodCategoryKeys.Favorites, ProfileId: profileId), ct));
        await store.RemoveHistoryAsync(profileId, movieKey.Value, ct);
        Assert.Empty(await store.ListHistoryAsync(profileId, VodKind.Movie, 100, ct));

        // Hidden: write via store → excluded from plain lists (query) and listed by the store.
        await store.SetHiddenAsync(profileId, secretKey.Value, hidden: true, ct);
        Assert.Contains(secretKey.Value, await store.ListHiddenAsync(profileId, ct));
        var visible = await query.ListAsync(new VodFilter(VodKind.Movie, ProfileId: profileId), ct);
        Assert.DoesNotContain(visible, t => t.Key == secretKey);
        await store.SetHiddenAsync(profileId, secretKey.Value, hidden: false, ct);
        Assert.Contains((await query.ListAsync(new VodFilter(VodKind.Movie, ProfileId: profileId), ct)),
            t => t.Key == secretKey);

        // Locked categories: flag surfaces in ListCategories; list hides unless session-unlocked.
        await store.SetCategoryLockedAsync("Action", locked: true, ct);
        Assert.Contains("Action", await store.ListLockedCategoriesAsync(ct));
        var categories = await query.ListCategoriesAsync(VodKind.Movie, ct: ct);
        Assert.True(categories.Single(c => c.Name == "Action").Locked);
        Assert.DoesNotContain(await query.ListAsync(new VodFilter(VodKind.Movie, ProfileId: profileId), ct),
            t => t.CategoryName == "Action");
        var unlocked = await query.ListAsync(
            new VodFilter(VodKind.Movie, ProfileId: profileId, UnlockedCategories: new HashSet<string> { "Action" }), ct);
        Assert.Contains(unlocked, t => t.CategoryName == "Action");
        await store.SetCategoryLockedAsync("Action", locked: false, ct);
        Assert.DoesNotContain("Action", await store.ListLockedCategoriesAsync(ct));
    }

    [Fact]
    public async Task Progress_Metadata_Settings_RoundTrip()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var store = new MobileVodLibraryStore(temp.Database);
        var ct = CancellationToken.None;
        var itemKey = new VodKey(sourceId, "movie:1").Value;

        await store.SaveProgressAsync(new VodProgress(profileId, itemKey, 12_345, 600_000, 777), ct);
        var progress = await store.GetProgressAsync(profileId, itemKey, ct);
        Assert.Equal(new VodProgress(profileId, itemKey, 12_345, 600_000, 777), progress);
        Assert.Equal(progress, (await store.ListProgressAsync(profileId, ct))[itemKey]);
        await store.ClearProgressAsync(profileId, itemKey, ct);
        Assert.Null(await store.GetProgressAsync(profileId, itemKey, ct));

        var metadata = new VodMetadata(itemKey, TmdbId: "42", TitleArtUrl: "https://img/a.jpg",
            Rating: 8.5, Year: 2024, FetchedAtMs: 999);
        await store.SaveMetadataAsync(metadata, ct);
        Assert.Equal(metadata, await store.GetMetadataAsync(itemKey, ct));
        Assert.Equal(metadata, (await store.ListMetadataAsync([itemKey, "missing"], ct))[itemKey]);

        await store.SetSettingAsync("pin", "hash", ct);
        Assert.Equal("hash", await store.GetSettingAsync("pin", ct));
        Assert.Null(await store.GetSettingAsync("missing", ct));
    }

    [Fact]
    public async Task WatchHistory_AndChannelFavorites_RoundTrip_AndQueryConsistency()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var ct = CancellationToken.None;

        // Watch history (snapshot semantics like legacy).
        var watch = new MobileWatchHistoryStore(temp.Database);
        var channel = new Channel(new ChannelId(sourceId, "news#h1"), "News One", 0, "http://x/1", "https://img/n.png", false);
        await watch.RecordAsync(channel, "News", new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero), ct);
        var entry = Assert.Single(await watch.ListAsync(10, ct));
        Assert.Equal(sourceId + ":news#h1", entry.Key);
        Assert.Equal("News One", entry.Name);
        Assert.Equal("News", entry.Category);
        await watch.RemoveAsync(entry.Key, ct);
        Assert.Empty(await watch.ListAsync(10, ct));

        // Channel favorites land in Room favorites LIVE rows the catalog reads join against.
        var favorites = new MobileChannelFavoriteStore(temp.Database);
        await favorites.SetAsync(profileId, channel.Id.SourceId + ":" + channel.Id.NativeId, "News One", favorite: true, ct);
        var favorite = Assert.Single(await favorites.ListAsync(profileId, ct));
        Assert.Equal(sourceId + ":news#h1", favorite.Key);
        Assert.Equal("News One", favorite.Name);
        Assert.StartsWith("live:", favorite.FactKey);

        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection,
            "SELECT COUNT(*) FROM favorites f JOIN channels c ON c.id = f.itemId WHERE f.mediaType='LIVE' AND f.profileId=" + profileId));

        await favorites.SetAsync(profileId, channel.Id.SourceId + ":" + channel.Id.NativeId, "News One", favorite: false, ct);
        Assert.Empty(await favorites.ListAsync(profileId, ct));
    }

    private static async Task<long> SeedAsync(MobileDatabase database)
    {
        var source = await new MobileCatalogSource(database).EnsureSourceAsync(
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true));
        await MobileCatalogUnitOfWork.PromoteSourceAsync(
            database,
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true),
            liveChannels: [new CatalogChannelDraft("news#h1", "News One", "News", "http://x/1", "https://img/n.png", false, EpgChannelId: "news")],
            vodTitles:
            [
                new VodTitle(new VodKey(source.Id, "movie:1"), VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4"),
                new VodTitle(new VodKey(source.Id, "movie:2"), VodKind.Movie, "Secret Movie", "Action", "http://x/s.mp4"),
            ],
            ct: CancellationToken.None,
            pruneVod: false,
            preserveProviderConfig: true);
        return source.Id;
    }

    private static async Task<long> SeedProfileAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES('P',0,0,0,1) RETURNING id");
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }
}
