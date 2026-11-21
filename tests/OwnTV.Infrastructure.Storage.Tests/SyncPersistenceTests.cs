using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class SyncPersistenceTests
{
    [Fact]
    public async Task SyncFactsRoundTripWithVersionGuard()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteSyncPayloadStore(temp.Database);
        var ct = CancellationToken.None;

        var initial = Payload(new Fact("fav:1", """{"v":1}""", 1_000, "aaa", false));
        await store.ApplyAsync(initial, ct);

        var exported = await store.ExportAsync(ct);
        var fact = Assert.Single(exported.Sections[BackupSection.Favorites].Facts);
        Assert.Equal("""{"v":1}""", fact.Json);

        // Older stamps never overwrite. An equal stamp with a lower device id also loses.
        await store.ApplyAsync(Payload(new Fact("fav:1", """{"v":0}""", 500, "zzz", false)), ct);
        await store.ApplyAsync(Payload(new Fact("fav:1", """{"v":0}""", 1_000, "aaa", false)), ct);
        fact = Assert.Single((await store.ExportAsync(ct)).Sections[BackupSection.Favorites].Facts);
        Assert.Equal("""{"v":1}""", fact.Json);

        // A newer tombstone wins.
        await store.ApplyAsync(Payload(new Fact("fav:1", "{}", 2_000, "bbb", true)), ct);
        fact = Assert.Single((await store.ExportAsync(ct)).Sections[BackupSection.Favorites].Facts);
        Assert.True(fact.Deleted);
        Assert.Equal(2_000, fact.UpdatedAtUtcMs);

        // A live fact with the same stamp and a higher device id cannot revive a tombstone.
        await store.ApplyAsync(Payload(new Fact("fav:1", """{"v":2}""", 2_000, "zzz", false)), ct);
        fact = Assert.Single((await store.ExportAsync(ct)).Sections[BackupSection.Favorites].Facts);
        Assert.True(fact.Deleted);
        Assert.Equal("{}", fact.Json);
    }

    [Fact]
    public async Task SyncSettingsRoundTrip()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteSyncSettings(temp.Database);
        var ct = CancellationToken.None;

        var defaults = await store.LoadAsync(ct);
        Assert.False(defaults.AutoSyncEnabled);
        Assert.Equal(8710, defaults.Port);

        var changed = new SyncPreferences(
            AutoSyncEnabled: true,
            Port: 9720,
            GapMs: 120_000,
            Sections: new HashSet<BackupSection> { BackupSection.Favorites, BackupSection.History });
        await store.SaveAsync(changed, ct);

        var loaded = await store.LoadAsync(ct);
        Assert.True(loaded.AutoSyncEnabled);
        Assert.Equal(9720, loaded.Port);
        Assert.Equal(120_000, loaded.GapMs);
        Assert.Equal(2, loaded.Sections.Count);
        Assert.Contains(BackupSection.Favorites, loaded.Sections);
    }

    private static BackupPayload Payload(Fact fact) =>
        new(
            1,
            new Dictionary<BackupSection, SectionData>
            {
                [BackupSection.Favorites] = new(BackupSection.Favorites, [fact])
            },
            new Dictionary<string, byte[]>());
}
