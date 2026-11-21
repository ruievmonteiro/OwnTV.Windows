using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class OverlaySettingsPersistenceTests
{
    [Fact]
    public async Task OverlaySettingsRoundTrip()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteOverlaySettings(temp.Database);

        Assert.Equal(OverlayPreferences.Default, await store.LoadAsync(CancellationToken.None));

        var saved = new OverlayPreferences(ClockEnabled: false, ClockFontSize: 48);
        await store.SaveAsync(saved, CancellationToken.None);

        Assert.Equal(saved, await store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task OverlaySettingsRejectInvalidClockSize()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteOverlaySettings(temp.Database);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SaveAsync(
            new OverlayPreferences(true, OverlayPreferences.MinClockFontSize - 1),
            CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SaveAsync(
            new OverlayPreferences(true, OverlayPreferences.MaxClockFontSize + 1),
            CancellationToken.None));
    }
}
