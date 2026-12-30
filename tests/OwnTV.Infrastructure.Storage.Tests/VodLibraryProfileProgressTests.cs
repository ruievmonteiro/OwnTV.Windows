using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Profile isolation for the playback lifecycle (history/progress/resume): playback captures its
/// profile at start and writes through the explicit-profile overloads, so a profile switch while
/// playback (or URL resolution) is in flight can never redirect progress or history into the
/// newly active profile. Temp synthetic DB only.
/// </summary>
public sealed class VodLibraryProfileProgressTests
{
    private sealed class TestFixture : IAsyncDisposable
    {
        public TempMobileDatabase Temp { get; }
        public long SourceId { get; }
        public long ProfileA { get; }
        public long ProfileB { get; }
        public VodLibraryService Service { get; }

        private TestFixture(TempMobileDatabase temp, long sourceId, long profileA, long profileB, VodLibraryService service)
        {
            Temp = temp;
            SourceId = sourceId;
            ProfileA = profileA;
            ProfileB = profileB;
            Service = service;
        }

        public static async Task<TestFixture> CreateAsync()
        {
            var temp = await TempMobileDatabase.CreateAsync();
            var sourceId = await SeedAsync(temp.Database);
            var profileA = await SeedProfileAsync(temp.Database, "Profile A");
            var profileB = await SeedProfileAsync(temp.Database, "Profile B");
            var service = CreateService(temp.Database, profileA);
            return new TestFixture(temp, sourceId, profileA, profileB, service);
        }

        public async ValueTask DisposeAsync() => Temp.Dispose();
    }

    private static async Task<long> SeedAsync(MobileDatabase database)
    {
        var source = await new MobileCatalogSource(database).EnsureSourceAsync(
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true));
        await MobileCatalogUnitOfWork.PromoteSourceAsync(
            database,
            new CatalogSourceDescriptor("P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true),
            liveChannels: [],
            vodTitles:
            [
                new VodTitle(new VodKey(source.Id, "movie:1"), VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4"),
            ],
            ct: CancellationToken.None,
            pruneVod: false,
            preserveProviderConfig: true);
        return source.Id;
    }

    private static async Task<long> SeedProfileAsync(MobileDatabase database, string name)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES($name,0,0,0,1) RETURNING id")
            .Bind("$name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static VodLibraryService CreateService(MobileDatabase database, long profileId)
    {
        var service = new VodLibraryService(new MobileVodQuery(database), new MobileVodLibraryStore(database));
        service.ProfileId = profileId;
        return service;
    }

    [Fact]
    public async Task Progress_SavedForCapturedProfile_SurvivesSwitch_ResumeIsolated()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var itemKey = new VodKey(fixture.SourceId, "movie:1").Value;

        var captured = fixture.Service.ProfileId; // Profile A, as captured at playback start
        await fixture.Service.SaveProgressAsync(itemKey, 123_000, 600_000, captured, ct);

        fixture.Service.ProfileId = fixture.ProfileB; // switch mid-playback

        Assert.Equal(123, await fixture.Service.GetResumeSecondsAsync(itemKey, fixture.ProfileA, ct));
        Assert.Equal(0, await fixture.Service.GetResumeSecondsAsync(itemKey, fixture.ProfileB, ct));

        var store = new MobileVodLibraryStore(fixture.Temp.Database);
        Assert.NotNull(await store.GetProgressAsync(fixture.ProfileA, itemKey, ct));
        Assert.Null(await store.GetProgressAsync(fixture.ProfileB, itemKey, ct));
    }

    [Fact]
    public async Task Progress_SavedAfterSwitch_WithCapturedProfile_NeverWritesToNewProfile()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var itemKey = new VodKey(fixture.SourceId, "movie:1").Value;
        var captured = fixture.Service.ProfileId;

        await fixture.Service.SaveProgressAsync(itemKey, 60_000, 600_000, captured, ct);
        fixture.Service.ProfileId = fixture.ProfileB;
        // Stale playback callback firing after the switch, still carrying the captured profile.
        await fixture.Service.SaveProgressAsync(itemKey, 300_000, 600_000, captured, ct);

        Assert.Equal(300, await fixture.Service.GetResumeSecondsAsync(itemKey, fixture.ProfileA, ct));
        Assert.Equal(0, await fixture.Service.GetResumeSecondsAsync(itemKey, fixture.ProfileB, ct));

        var store = new MobileVodLibraryStore(fixture.Temp.Database);
        Assert.Null(await store.GetProgressAsync(fixture.ProfileB, itemKey, ct));
    }

    [Fact]
    public async Task History_RecordedForCapturedProfile_LandsOnlyThereAfterSwitch()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var title = new VodTitle(new VodKey(fixture.SourceId, "movie:1"), VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4");
        var captured = fixture.Service.ProfileId;

        fixture.Service.ProfileId = fixture.ProfileB; // switch during resolution, before history write
        await fixture.Service.RecordHistoryAsync(title, captured, ct);

        var store = new MobileVodLibraryStore(fixture.Temp.Database);
        Assert.Equal([title.Key.Value], await store.ListHistoryAsync(fixture.ProfileA, VodKind.Movie, 100, ct));
        Assert.Empty(await store.ListHistoryAsync(fixture.ProfileB, VodKind.Movie, 100, ct));
    }

    [Fact]
    public async Task ClearProgress_ExplicitProfile_DoesNotClearTheOtherProfile()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var itemKey = new VodKey(fixture.SourceId, "movie:1").Value;

        await fixture.Service.SaveProgressAsync(itemKey, 100_000, 600_000, fixture.ProfileA, ct);
        await fixture.Service.SaveProgressAsync(itemKey, 200_000, 600_000, fixture.ProfileB, ct);

        await fixture.Service.ClearProgressAsync(itemKey, fixture.ProfileA, ct);

        Assert.Equal(0, await fixture.Service.GetResumeSecondsAsync(itemKey, fixture.ProfileA, ct));
        Assert.Equal(200, await fixture.Service.GetResumeSecondsAsync(itemKey, fixture.ProfileB, ct));
    }

    [Fact]
    public async Task Progress_SurvivesStoreReopen()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var itemKey = new VodKey(fixture.SourceId, "movie:1").Value;

        await fixture.Service.SaveProgressAsync(itemKey, 222_000, 600_000, fixture.ProfileA, ct);

        var reopened = CreateService(fixture.Temp.Database, fixture.ProfileB);
        Assert.Equal(222, await reopened.GetResumeSecondsAsync(itemKey, fixture.ProfileA, ct));
        Assert.Equal(0, await reopened.GetResumeSecondsAsync(itemKey, fixture.ProfileB, ct));
    }

    [Fact]
    public async Task LegacyParameterlessOverloads_StillUseTheActiveProfile()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var itemKey = new VodKey(fixture.SourceId, "movie:1").Value;
        var title = new VodTitle(new VodKey(fixture.SourceId, "movie:1"), VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4");

        await fixture.Service.SaveProgressAsync(itemKey, 90_000, 600_000, ct);
        await fixture.Service.RecordHistoryAsync(title, ct);
        Assert.Equal(90, await fixture.Service.GetResumeSecondsAsync(itemKey, ct));

        var store = new MobileVodLibraryStore(fixture.Temp.Database);
        Assert.NotNull(await store.GetProgressAsync(fixture.ProfileA, itemKey, ct));
        Assert.Null(await store.GetProgressAsync(fixture.ProfileB, itemKey, ct));
        Assert.Equal([title.Key.Value], await store.ListHistoryAsync(fixture.ProfileA, VodKind.Movie, 100, ct));
        Assert.Empty(await store.ListHistoryAsync(fixture.ProfileB, VodKind.Movie, 100, ct));
    }
}
