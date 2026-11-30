using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class SyncStateStoreTests
{
    [Fact]
    public async Task PairedDevicesRoundTripAndCascade()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteSyncStateStore(temp.Database);

        var device = new PairedDevice(
            "dev-b",
            "Portátil",
            "secret-b",
            "192.168.1.20",
            8710,
            DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000));

        await store.UpsertPairedAsync(device, CancellationToken.None);

        var loaded = await store.GetPairedAsync("dev-b", CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal(device with { PairedAtUtc = default }, loaded with { PairedAtUtc = default });
        Assert.Equal(device.PairedAtUtc.ToUnixTimeMilliseconds(), loaded.PairedAtUtc.ToUnixTimeMilliseconds());
        Assert.Single(await store.ListPairedAsync(CancellationToken.None));

        await store.UpsertAgreementAsync(
            new AutoSyncAgreement("dev-b", new HashSet<string> { "Favorites" }, 1, "Default", 60_000, 0, 0, 0),
            CancellationToken.None);
        Assert.NotNull(await store.GetAgreementAsync("dev-b", CancellationToken.None));

        await store.RemovePairedAsync("dev-b", CancellationToken.None);
        Assert.Null(await store.GetPairedAsync("dev-b", CancellationToken.None));
        Assert.Null(await store.GetAgreementAsync("dev-b", CancellationToken.None));
    }

    [Fact]
    public async Task DueAgreementsRespectTheGap()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteSyncStateStore(temp.Database);

        await store.UpsertPairedAsync(
            new PairedDevice("dev", "Dev", "s", "10.0.0.2", 8710, DateTimeOffset.UtcNow),
            CancellationToken.None);

        await store.UpsertAgreementAsync(
            new AutoSyncAgreement("dev", new HashSet<string> { "Favorites" }, 1, "Default", 60_000, 1_700_000_000_000, 1_700_000_000_000, 0),
            CancellationToken.None);

        var notYet = await store.ListDueAgreementsAsync(1_700_000_030_000, CancellationToken.None);
        Assert.Empty(notYet);

        var due = await store.ListDueAgreementsAsync(1_700_000_060_000, CancellationToken.None);
        var agreement = Assert.Single(due);
        Assert.Equal("dev", agreement.DeviceId);
        Assert.Contains("Favorites", agreement.Sections);
    }

    [Fact]
    public async Task NonceCannotBeReplayed()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteSyncStateStore(temp.Database);
        const long now = 1_700_000_000_000;

        Assert.True(await store.TryRememberNonceAsync("nonce-1", now, CancellationToken.None));
        Assert.False(await store.TryRememberNonceAsync("nonce-1", now + 1, CancellationToken.None));
        Assert.True(await store.TryRememberNonceAsync("nonce-2", now + 1, CancellationToken.None));
    }

    [Fact]
    public async Task DeviceIdentityIsStableAcrossInstances()
    {
        using var temp = await TempDatabase.CreateAsync();

        var first = new SqliteDeviceIdentity(temp.Database);
        var second = new SqliteDeviceIdentity(temp.Database);

        Assert.False(string.IsNullOrWhiteSpace(first.DeviceId));
        Assert.Equal(first.DeviceId, second.DeviceId);
        Assert.Equal(first.Name, second.Name);
    }
}
