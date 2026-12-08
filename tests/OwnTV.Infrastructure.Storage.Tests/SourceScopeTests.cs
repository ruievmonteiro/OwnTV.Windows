namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>Per-source Live/Movies/Series scope: explicitly saved, never reset by re-import.</summary>
public sealed class SourceScopeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SaveScope_RoundTripsPerSource()
    {
        using var temp = await TempDatabase.CreateAsync();
        var repository = new SqliteSourceRepository(temp.Database);
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor("Provider", "m3u", "https://host/list.m3u", "https://host/list.m3u"), Ct);

        await repository.SaveScopeAsync(source.Id, false, true, false, Ct);

        var edited = await repository.GetAsync(source.Id, Ct);
        Assert.False(edited!.SyncLive);
        Assert.True(edited.SyncMovies);
        Assert.False(edited.SyncSeries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reimport_DoesNotResetScope(bool preserveProviderConfig)
    {
        using var temp = await TempDatabase.CreateAsync();
        var repository = new SqliteSourceRepository(temp.Database);
        var writer = new CatalogWriter(temp.Database);
        var descriptor = new CatalogSourceDescriptor(
            "Provider", "m3u", "https://host/list.m3u", "https://host/list.m3u",
            PreserveProviderConfig: preserveProviderConfig);
        var source = await writer.EnsureSourceAsync(descriptor, Ct);

        await repository.SaveScopeAsync(source.Id, false, false, true, Ct);
        await writer.EnsureSourceAsync(descriptor, Ct);

        var edited = await repository.GetAsync(source.Id, Ct);
        Assert.False(edited!.SyncLive);
        Assert.False(edited.SyncMovies);
        Assert.True(edited.SyncSeries);
    }

    [Fact]
    public async Task Insert_AppliesRequestedScope()
    {
        using var temp = await TempDatabase.CreateAsync();
        var repository = new SqliteSourceRepository(temp.Database);
        var source = await new CatalogWriter(temp.Database).EnsureSourceAsync(
            new CatalogSourceDescriptor(
                "Provider", "m3u", "https://host/list.m3u", "https://host/list.m3u",
                SyncLive: false, SyncMovies: false, SyncSeries: true), Ct);

        var edited = await repository.GetAsync(source.Id, Ct);
        Assert.False(edited!.SyncLive);
        Assert.False(edited.SyncMovies);
        Assert.True(edited.SyncSeries);
    }
}
