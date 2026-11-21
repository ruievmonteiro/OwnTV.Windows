using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class LanguageSettingsTests
{
    [Fact]
    public async Task LanguageDefaultsToPortugueseAndRoundTrips()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteLanguageSettingsStore(temp.Database);

        var current = await store.LoadAsync(CancellationToken.None);
        Assert.Equal("pt-PT", current.Culture);

        await store.SaveAsync(new LanguageSettings("en-US"), CancellationToken.None);
        Assert.Equal("en-US", (await store.LoadAsync(CancellationToken.None)).Culture);
    }
}
