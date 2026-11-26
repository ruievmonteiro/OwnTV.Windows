using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class GeneralSettingsPersistenceTests
{
    [Fact]
    public async Task GeneralSettingsRoundTrip()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteGeneralSettings(temp.Database);

        var loaded = await store.LoadAsync(CancellationToken.None);
        Assert.True(loaded.GetBool("animations"));
        Assert.Equal(100, loaded.GetInt("popup_size"));
        Assert.Equal(100, loaded.GetInt("volume"));
        Assert.True(loaded.GetBool("channel_numbers"));
        Assert.Equal(100, loaded.GetInt("guide_density"));
        Assert.Equal(3, loaded.GetInt("keep_watching"));
        Assert.True(loaded.GetBool("guide_follow_live"));
        Assert.True(loaded.GetBool("guide_catchup"));
        Assert.True(loaded.GetBool("watch_history"));
        Assert.False(loaded.GetBool("wifi_only"));
        Assert.False(loaded.GetBool("profile_lock"));
        Assert.False(loaded.GetBool("settings_lock"));
        Assert.Equal(string.Empty, loaded.Get("settings_lock_pin"));
        Assert.False(loaded.GetBool("measured_stats"));
        Assert.False(loaded.GetBool("logging"));

        var saved = loaded
            .With("theme", "light")
            .With("ambient_glow", true)
            .With("popup_size", 125);
        await store.SaveAsync(saved, CancellationToken.None);

        loaded = await store.LoadAsync(CancellationToken.None);
        Assert.Equal("light", loaded.Get("theme"));
        Assert.True(loaded.GetBool("ambient_glow"));
        Assert.Equal(125, loaded.GetInt("popup_size"));
        Assert.True(loaded.GetBool("channel_numbers"));
    }

    [Fact]
    public async Task GeneralSettingsOverwriteKeepsLatestValues()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteGeneralSettings(temp.Database);

        await store.SaveAsync(new GeneralSettings().With("vod_view", "list"), CancellationToken.None);
        await store.SaveAsync(new GeneralSettings().With("vod_view", "grid"), CancellationToken.None);

        Assert.Equal("grid", (await store.LoadAsync(CancellationToken.None)).Get("vod_view"));
    }
}
