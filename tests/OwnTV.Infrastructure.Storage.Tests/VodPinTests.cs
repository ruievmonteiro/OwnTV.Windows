using OwnTV.Application.Vod;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class VodPinTests
{
    [Fact]
    public async Task CategoryPin_IsHashedPersistedAndSessionOnly()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var store = new MobileVodLibraryStore(temp.Database);
        var library = new VodLibraryService(new MobileVodQuery(temp.Database), store);

        await library.EnsureLoadedAsync(ct);
        Assert.False(library.HasPin);

        await library.SetPinAsync("1234", ct);
        Assert.True(library.HasPin);
        var stored = await store.GetSettingAsync("pin", ct);
        Assert.NotEqual("1234", stored);
        Assert.True(ProfilePin.Verify("1234", stored));

        Assert.True(library.TryUnlock("Adult", "1234"));
        Assert.True(library.IsUnlocked("Adult"));
        library.Relock();
        Assert.False(library.IsUnlocked("Adult"));
        Assert.False(library.TryUnlock("Adult", "0000"));
    }

    [Fact]
    public async Task ReloadedLibrary_StillAcceptsThePersistedPin()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var store = new MobileVodLibraryStore(temp.Database);
        await store.SetSettingAsync("pin", ProfilePin.Hash("4321"), ct);

        var reopened = new VodLibraryService(new MobileVodQuery(temp.Database), store);
        await reopened.EnsureLoadedAsync(ct);

        Assert.True(reopened.HasPin);
        Assert.True(reopened.TryUnlock("Adult", "4321"));
    }
}
