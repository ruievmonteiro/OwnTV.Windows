using Microsoft.Data.Sqlite;
using OwnTV.Core.Playback;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Track-language memory (16.3) on the existing <c>playback_prefs</c> table: save/reopen,
/// two-profile isolation, per-column writes not clobbering siblings, and sourceId derived
/// from the pin key. Temp DBs only.
/// </summary>
public sealed class MobilePlaybackTrackPrefsStoreTests
{
    private const string MovieKey = "10:MOVIE:550";
    private const string SeriesKey = "10:EPISODE:1396";

    private static async Task<long> SeedProfileAsync(MobileDatabase database, string name)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command(
                "INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES($name,0,0,0,1) RETURNING id")
            .Bind("$name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task SaveAndReopen_ReturnsRememberedLanguages()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await SeedProfileAsync(temp.Database, "Main");
        var ct = CancellationToken.None;
        var store = new MobilePlaybackTrackPrefsStore(temp.Database);

        var before = await store.GetTracksAsync(profileId, MovieKey, ct);
        Assert.Null(before.AudioLang);
        Assert.Null(before.SubtitleLang);

        await store.SetAudioLangAsync(profileId, MovieKey, "deu", ct);
        await store.SetSubtitleLangAsync(profileId, MovieKey, TrackMemoryPolicy.SubtitlesOff, ct);

        // Reopen: a fresh store over the same database file sees the same rows.
        var reopened = new MobilePlaybackTrackPrefsStore(temp.Database);
        var loaded = await reopened.GetTracksAsync(profileId, MovieKey, ct);
        Assert.Equal("deu", loaded.AudioLang);
        Assert.Equal(TrackMemoryPolicy.SubtitlesOff, loaded.SubtitleLang);

        // The disabled-subtitle state is a stored value, not an absent preference.
        await using var connection = await temp.Database.OpenAsync(ct);
        var row = await PlaybackPrefsDao.GetAsync(connection, profileId, MovieKey, ct);
        Assert.NotNull(row);
        Assert.Equal("off", row!.SubtitleLang);
        Assert.Equal(10, row.SourceId); // derived from the pin key, as Core's DAO does
    }

    [Fact]
    public async Task ProfilesAreIsolated()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var mainId = await SeedProfileAsync(temp.Database, "Main");
        var kidsId = await SeedProfileAsync(temp.Database, "Kids");
        var otherId = await SeedProfileAsync(temp.Database, "Other");
        var ct = CancellationToken.None;
        var store = new MobilePlaybackTrackPrefsStore(temp.Database);

        await store.SetAudioLangAsync(mainId, SeriesKey, "fra", ct);
        await store.SetAudioLangAsync(kidsId, SeriesKey, "jpn", ct);
        await store.SetSubtitleLangAsync(kidsId, SeriesKey, "kor", ct);

        var main = await store.GetTracksAsync(mainId, SeriesKey, ct);
        Assert.Equal("fra", main.AudioLang);
        Assert.Null(main.SubtitleLang);

        var kids = await store.GetTracksAsync(kidsId, SeriesKey, ct);
        Assert.Equal("jpn", kids.AudioLang);
        Assert.Equal("kor", kids.SubtitleLang);

        // A third profile that never played the item has nothing remembered.
        var other = await store.GetTracksAsync(otherId, SeriesKey, ct);
        Assert.Null(other.AudioLang);
        Assert.Null(other.SubtitleLang);
    }

    [Fact]
    public async Task PerColumnWrites_PreserveSiblingsAndZoomVolume()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await SeedProfileAsync(temp.Database, "Main");
        var ct = CancellationToken.None;
        var store = new MobilePlaybackTrackPrefsStore(temp.Database);

        await using (var connection = await temp.Database.OpenAsync(ct))
        {
            await PlaybackPrefsDao.SetZoomAsync(connection, profileId, MovieKey, "fill", ct);
            await PlaybackPrefsDao.SetVolumeAsync(connection, profileId, MovieKey, 130, ct);
        }

        await store.SetSubtitleLangAsync(profileId, MovieKey, "spa", ct);
        await store.SetAudioLangAsync(profileId, MovieKey, "ita", ct);

        await using var check = await temp.Database.OpenAsync(ct);
        var row = await PlaybackPrefsDao.GetAsync(check, profileId, MovieKey, ct);
        Assert.NotNull(row);
        Assert.Equal("fill", row!.ZoomMode);
        Assert.Equal(130, row.VolumeBoost);
        Assert.Equal("ita", row.AudioLang);
        Assert.Equal("spa", row.SubtitleLang);
    }

    [Fact]
    public async Task UrlKeyedRowsHaveUnknownSource_AndStayPlayable()
    {
        // Legacy URL keys (no remoteId) take sourceId -1, exactly as Core's DAO.
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await SeedProfileAsync(temp.Database, "Main");
        var ct = CancellationToken.None;
        var store = new MobilePlaybackTrackPrefsStore(temp.Database);
        const string urlKey = "http://panel.example:8080/live/u/p/1.ts";

        await store.SetAudioLangAsync(profileId, urlKey, "eng", ct);

        await using var connection = await temp.Database.OpenAsync(ct);
        var row = await PlaybackPrefsDao.GetAsync(connection, profileId, urlKey, ct);
        Assert.NotNull(row);
        Assert.Equal(-1, row!.SourceId);
    }
}
