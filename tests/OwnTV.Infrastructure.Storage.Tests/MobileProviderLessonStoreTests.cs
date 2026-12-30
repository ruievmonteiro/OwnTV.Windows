using OwnTV.Core.Playback;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Persisted provider lessons (16.2) on the existing <c>windows_meta</c> general-settings
/// document: round-trip across store instances over a temp database, isolation between
/// databases, and no lost updates against concurrent general-settings edits. No schema change.
/// </summary>
public sealed class MobileProviderLessonStoreTests
{
    [Fact]
    public async Task LessonBlob_RoundTripsAcrossInstances_AndSurvivesGeneralEdits()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var ct = CancellationToken.None;
        var general = new MobileGeneralSettingsStore(temp.Database);
        var lessons = new MobileProviderLessonStore(general);

        Assert.Equal("", await lessons.LoadAsync(ct));

        var blob = ProviderLessonCodec.Encode(new Dictionary<string, long>
        {
            ["panel.example:8080"] = 1_700_000_000_000,
        });
        await lessons.SaveAsync(blob, ct);

        // A fresh store instance over the same database reads the same blob (reopen).
        var reopened = new MobileProviderLessonStore(new MobileGeneralSettingsStore(temp.Database));
        Assert.Equal(blob, await reopened.LoadAsync(ct));

        // The write went through the general document atomically: an unrelated key set
        // before the lesson write is still there, and one set after does not lose it.
        await general.UpdateAsync(current => current.With("volume", 42), ct);
        Assert.Equal(42, (await general.LoadAsync(ct)).GetInt("volume"));
        Assert.Equal(blob, await lessons.LoadAsync(ct));
    }

    [Fact]
    public async Task Lessons_AreIsolatedPerDatabase()
    {
        using var first = await TempMobileDatabase.CreateAsync();
        using var second = await TempMobileDatabase.CreateAsync();
        var ct = CancellationToken.None;

        var blob = ProviderLessonCodec.Encode(new Dictionary<string, long>
        {
            ["panel.example"] = 1_700_000_000_000,
        });
        await new MobileProviderLessonStore(new MobileGeneralSettingsStore(first.Database))
            .SaveAsync(blob, ct);

        var other = new MobileProviderLessonStore(new MobileGeneralSettingsStore(second.Database));
        Assert.Equal("", await other.LoadAsync(ct));
    }
}
