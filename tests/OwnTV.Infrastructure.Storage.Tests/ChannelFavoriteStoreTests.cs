using System.Text.Json;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class ChannelFavoriteStoreTests
{
    [Fact]
    public async Task ChannelFavoritesRoundTripThroughBackupSection()
    {
        using var temp = await TempDatabase.CreateAsync();
        var identity = new SqliteDeviceIdentity(temp.Database);
        var store = new SqliteChannelFavoriteStore(temp.Database, identity);
        var payloads = new SqliteSyncPayloadStore(temp.Database);
        var ct = CancellationToken.None;

        await store.SetAsync(1, "7:news", "News", true, ct);

        var favorite = Assert.Single(await store.ListAsync(1, ct));
        Assert.Equal("7:news", favorite.Key);
        Assert.Equal("News", favorite.Name);
        Assert.Equal(ChannelFavoriteKeys.Build(1, "7:news"), favorite.FactKey);

        var exported = await payloads.ExportAsync(ct);
        var fact = Assert.Single(exported.Sections[BackupSection.Favorites].Facts);
        Assert.Equal(favorite.FactKey, fact.EntityKey);
        Assert.False(fact.Deleted);
        using (var document = JsonDocument.Parse(fact.Json))
        {
            Assert.Equal("News", document.RootElement.GetProperty("name").GetString());
        }

        await store.SetAsync(1, "7:news", "News", false, ct);
        Assert.Empty(await store.ListAsync(1, ct));

        await store.SetAsync(1, "7:sport", "Sport", true, ct);
        Assert.Empty(await store.ListAsync(2, ct));
        Assert.Equal("7:sport", Assert.Single(await store.ListAsync(1, ct)).Key);
    }
}
