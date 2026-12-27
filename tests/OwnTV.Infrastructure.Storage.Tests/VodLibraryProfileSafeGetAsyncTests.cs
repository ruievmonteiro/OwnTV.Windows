using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Application.Vod;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Deterministic tests for the profile-safe VOD title resolution in VodLibraryService.
/// Verifies that <see cref="VodLibraryService.GetAsync(OwnTV.Core.Domain.VodKey,long,bool,System.Threading.CancellationToken)"/>
/// evaluates the kids filter against the captured context, so a profile switch during the async
/// resolution cannot flip the result, and that the legacy overload keeps its behavior.
/// </summary>
public sealed class VodLibraryProfileSafeGetAsyncTests
{
    private sealed class TestFixture : IAsyncDisposable
    {
        public TempMobileDatabase Temp { get; }
        public long SourceId { get; }
        public long ProfileAdult { get; }
        public long ProfileKids { get; }
        public VodLibraryService Service { get; }

        private TestFixture(
            TempMobileDatabase temp,
            long sourceId,
            long profileAdult,
            long profileKids,
            VodLibraryService service)
        {
            Temp = temp;
            SourceId = sourceId;
            ProfileAdult = profileAdult;
            ProfileKids = profileKids;
            Service = service;
        }

        public static async Task<TestFixture> CreateAsync()
        {
            var temp = await TempMobileDatabase.CreateAsync();
            var sourceId = await SeedAsync(temp.Database);
            var profileAdult = await SeedProfileAsync(temp.Database, "Adult");
            var profileKids = await SeedProfileAsync(temp.Database, "Kids");
            var service = CreateService(temp.Database);
            return new TestFixture(temp, sourceId, profileAdult, profileKids, service);
        }

        public async ValueTask DisposeAsync()
        {
            Temp.Dispose();
        }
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
                new VodTitle(new VodKey(source.Id, "movie:2"), VodKind.Movie, "Beta Adult Movie", "XXX", "http://x/b.mp4"),
                new VodTitle(new VodKey(source.Id, "s:1"), VodKind.Series, "Gamma Series", "Sci-Fi", "http://x/g.mp4"),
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

    private static VodLibraryService CreateService(MobileDatabase database)
        => new(new MobileVodQuery(database), new MobileVodLibraryStore(database));

    [Fact]
    public async Task GetAsync_AdultToKidsSwitch_AdultContextStillResolvesAdultTitle()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var adultTitleKey = new VodKey(fixture.SourceId, "movie:2"); // "XXX" category
        fixture.Service.ProfileId = fixture.ProfileAdult;
        fixture.Service.KidsOnly = false;

        var gate = new SemaphoreSlim(0, 1);
        var resolved = new TaskCompletionSource<VodTitle?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var getTask = Task.Run(async () =>
        {
            // Wait until the main thread has switched the active profile to Kids
            await gate.WaitAsync(CancellationToken.None);
            fixture.Service.KidsOnly = true;
            var title = await fixture.Service.GetAsync(adultTitleKey, fixture.ProfileAdult, kidsOnly: false);
            resolved.TrySetResult(title);
        }, CancellationToken.None);

        // The captured adult context must survive the active-profile switch
        gate.Release();
        var title = await resolved.Task;

        Assert.NotNull(title);
        Assert.Equal("Beta Adult Movie", title!.Name);

        // The same resolution under the new (kids) context must be filtered out
        Assert.Null(await fixture.Service.GetAsync(adultTitleKey, fixture.ProfileKids, kidsOnly: true));
        await getTask;
    }

    [Fact]
    public async Task GetAsync_KidsToAdultSwitch_KidsContextStillFiltersAdultTitle()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var adultTitleKey = new VodKey(fixture.SourceId, "movie:2"); // "XXX" category
        fixture.Service.ProfileId = fixture.ProfileKids;
        fixture.Service.KidsOnly = true;

        var gate = new SemaphoreSlim(0, 1);
        var resolved = new TaskCompletionSource<VodTitle?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var getTask = Task.Run(async () =>
        {
            await gate.WaitAsync(CancellationToken.None);
            fixture.Service.KidsOnly = false;
            var title = await fixture.Service.GetAsync(adultTitleKey, fixture.ProfileKids, kidsOnly: true);
            resolved.TrySetResult(title);
        }, CancellationToken.None);

        // The captured kids context must keep filtering even after the active profile became adult
        gate.Release();
        var title = await resolved.Task;

        Assert.Null(title);

        // The adult context resolves the same title
        Assert.NotNull(await fixture.Service.GetAsync(adultTitleKey, fixture.ProfileAdult, kidsOnly: false));
        await getTask;
    }

    [Fact]
    public async Task GetAsync_ProfileSwitchDuringResolution_FavoriteWriteStaysOnCapturedProfile()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var ct = CancellationToken.None;
        var movieKey = new VodKey(fixture.SourceId, "movie:1");
        fixture.Service.ProfileId = fixture.ProfileAdult;
        fixture.Service.KidsOnly = false;

        var resolved = new TaskCompletionSource<VodTitle?>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Simulate HandleFavoriteToggleAsync: capture context, start GetAsync, switch profile
        // while it is in flight, then persist the favorite with the captured profile id.
        var toggleTask = Task.Run(async () =>
        {
            var capturedProfileId = fixture.ProfileAdult;
            var capturedKidsOnly = fixture.Service.KidsOnly;
            fixture.Service.ProfileId = fixture.ProfileKids;
            fixture.Service.KidsOnly = true;

            var getTaskInner = fixture.Service.GetAsync(movieKey, capturedProfileId, capturedKidsOnly, ct);

            // While the resolution is in flight the profile context changes; the write must
            // still target the captured profile.
            var title = await getTaskInner;
            if (title is null)
            {
                resolved.TrySetResult(null);
                return;
            }

            await fixture.Service.SetFavoriteAsync(title, favorite: true, capturedProfileId, ct);
            resolved.TrySetResult(title);
        }, ct);

        var resolvedTitle = await resolved.Task;
        Assert.NotNull(resolvedTitle);
        await toggleTask;

        // The favorite landed on the captured adult profile, never on the kids profile
        Assert.True(await fixture.Service.IsFavoriteAsync(movieKey, fixture.ProfileAdult, ct));
        Assert.False(await fixture.Service.IsFavoriteAsync(movieKey, fixture.ProfileKids, ct));
    }

    [Fact]
    public async Task GetAsync_LegacyOverload_UsesActiveProfileContext()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var adultTitleKey = new VodKey(fixture.SourceId, "movie:2"); // "XXX" category

        // Active adult profile: the legacy overload resolves the adult title
        fixture.Service.ProfileId = fixture.ProfileAdult;
        fixture.Service.KidsOnly = false;
        var adult = await fixture.Service.GetAsync(adultTitleKey);
        Assert.NotNull(adult);
        Assert.Equal("Beta Adult Movie", adult!.Name);

        // Active kids profile: the legacy overload filters it out
        fixture.Service.ProfileId = fixture.ProfileKids;
        fixture.Service.KidsOnly = true;
        Assert.Null(await fixture.Service.GetAsync(adultTitleKey));

        // A neutral title resolves under both contexts
        var neutralKey = new VodKey(fixture.SourceId, "movie:1");
        Assert.NotNull(await fixture.Service.GetAsync(neutralKey));
    }

    [Fact]
    public async Task GetAsync_PerProfileContexts_DoNotContaminateEachOther()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var adultTitleKey = new VodKey(fixture.SourceId, "movie:2");
        var neutralKey = new VodKey(fixture.SourceId, "movie:1");

        // Interleave explicit resolutions for both contexts: the kids context must never
        // surface the adult title, no matter the resolution order of the concurrent calls.
        var tasks = new List<Task<(VodTitle? Title, bool KidsOnly, bool AdultTitle)>>();
        for (var i = 0; i < 4; i++)
        {
            foreach (var kidsOnly in new[] { false, true })
            {
                tasks.Add(WrapAsync(fixture.Service.GetAsync(neutralKey, fixture.ProfileAdult, kidsOnly), kidsOnly, adultTitle: false));
                tasks.Add(WrapAsync(fixture.Service.GetAsync(adultTitleKey, fixture.ProfileAdult, kidsOnly), kidsOnly, adultTitle: true));
            }
        }

        foreach (var result in await Task.WhenAll(tasks))
        {
            if (result.KidsOnly && result.AdultTitle)
            {
                Assert.Null(result.Title); // kids context never resolves the adult title
            }
            else
            {
                Assert.NotNull(result.Title); // every other combination resolves
            }
        }
    }

    private static async Task<(VodTitle? Title, bool KidsOnly, bool AdultTitle)> WrapAsync(
        Task<VodTitle?> resolution,
        bool kidsOnly,
        bool adultTitle)
    {
        return (await resolution.ConfigureAwait(false), kidsOnly, adultTitle);
    }

    [Fact]
    public async Task GetAsync_UnknownKey_ReturnsNull()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var unknownKey = new VodKey(fixture.SourceId, "movie:missing");

        Assert.Null(await fixture.Service.GetAsync(unknownKey, fixture.ProfileAdult, kidsOnly: false));
        Assert.Null(await fixture.Service.GetAsync(unknownKey));
    }

    [Fact]
    public async Task GetAsync_CanceledToken_ThrowsOperationCanceledException()
    {
        await using var fixture = await TestFixture.CreateAsync();
        var movieKey = new VodKey(fixture.SourceId, "movie:1");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Service.GetAsync(movieKey, fixture.ProfileAdult, kidsOnly: false, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Service.GetAsync(movieKey, cts.Token));
    }
}
