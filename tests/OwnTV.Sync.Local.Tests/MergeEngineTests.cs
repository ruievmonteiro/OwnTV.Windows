using OwnTV.Core.Ports;
using OwnTV.Sync.Local.Abstractions;

namespace OwnTV.Sync.Local.Tests;

public sealed class MergeEngineTests
{
    private const long Now = 1_800_000_000_000;
    private static readonly BackupSection[] AllSections = Enum.GetValues<BackupSection>();

    private readonly MergeEngine _engine = new();

    [Fact]
    public void RemoteNewerFactWins()
    {
        var result = Merge(
            [Fact("ch:1", Now - 2_000, "a", """{"v":1}""")],
            [Fact("ch:1", Now - 1_000, "b", """{"v":2}""")]);

        var change = Assert.Single(result.Changes);
        Assert.Equal(MergeDecision.TakeRemote, change.Decision);
        Assert.Equal("""{"v":2}""", change.Json);
        Assert.Equal("b", change.Version.DeviceId);
    }

    [Fact]
    public void LocalNewerFactWins()
    {
        var result = Merge(
            [Fact("ch:1", Now - 1_000, "a", """{"v":3}""")],
            [Fact("ch:1", Now - 2_000, "b", """{"v":2}""")]);

        var change = Assert.Single(result.Changes);
        Assert.Equal(MergeDecision.TakeLocal, change.Decision);
        Assert.Equal("""{"v":3}""", change.Json);
    }

    [Fact]
    public void TombstoneWinsOnEqualStamp()
    {
        var result = Merge(
            [Fact("fav:1", Now - 1_000, "a", """{"on":true}""")],
            [Fact("fav:1", Now - 1_000, "b", "{}", deleted: true)]);

        var change = Assert.Single(result.Changes);
        Assert.Equal(MergeDecision.Tombstone, change.Decision);
        Assert.Null(change.Json);
        Assert.True(change.Version.Deleted);
    }

    [Fact]
    public void LiveFactBeatsOlderTombstone()
    {
        var result = Merge(
            [Fact("fav:1", Now - 1_000, "a", """{"on":true}""")],
            [Fact("fav:1", Now - 5_000, "b", "{}", deleted: true)]);

        var change = Assert.Single(result.Changes);
        Assert.Equal(MergeDecision.TakeLocal, change.Decision);
        Assert.False(change.Version.Deleted);
    }

    [Fact]
    public void EqualStampAndDeviceWithDifferentJsonIsAConflict()
    {
        var result = Merge(
            [Fact("fav:1", Now - 1_000, "same", """{"v":1}""")],
            [Fact("fav:1", Now - 1_000, "same", """{"v":2}""")]);

        var change = Assert.Single(result.Changes);
        Assert.Equal(MergeDecision.Conflict, change.Decision);
        Assert.Equal("""{"v":1}""", change.Json);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal("fav:1", conflict.EntityKey);
    }

    [Fact]
    public void EqualStampDifferentDevicesBreakTieByDeviceId()
    {
        var result = Merge(
            [Fact("fav:1", Now - 1_000, "aaa", """{"v":1}""")],
            [Fact("fav:1", Now - 1_000, "bbb", """{"v":2}""")]);

        var change = Assert.Single(result.Changes);
        Assert.Equal(MergeDecision.TakeRemote, change.Decision);
        Assert.Empty(result.Conflicts);
    }

    [Fact]
    public void OldTombstonesArePruned()
    {
        var stale = Now - (31 * 24 * 60 * 60 * 1000L);
        var result = Merge([], [Fact("fav:1", stale, "b", "{}", deleted: true)]);

        Assert.Empty(result.Changes);
    }

    [Fact]
    public void SectionsOutsideTheAgreementAreIgnored()
    {
        var result = Merge(
            [Fact("fav:1", Now - 1_000, "a")],
            [Fact("fav:1", Now - 2_000, "b")],
            allowed: [BackupSection.History]);

        Assert.Empty(result.Changes);
    }

    [Fact]
    public void LocalOnlyFactsAreReportedAsTakeLocal()
    {
        var result = Merge([Fact("hist:1", Now - 1_000, "a", """{"pos":42}""")], []);

        var change = Assert.Single(result.Changes);
        Assert.Equal(MergeDecision.TakeLocal, change.Decision);
    }

    [Fact]
    public void DuplicateEntityKeysKeepTheFirstFact()
    {
        var result = Merge(
            [],
            [
                Fact("dup", Now - 2_000, "b", """{"v":1}"""),
                Fact("dup", Now - 1_000, "b", """{"v":2}""")
            ]);

        var change = Assert.Single(result.Changes);
        Assert.Equal("""{"v":1}""", change.Json);
    }

    private MergeResult Merge(
        Fact[] local,
        Fact[] remote,
        BackupSection[]? allowed = null) =>
        _engine.Merge(new MergeInput(
            Payload(local),
            Payload(remote),
            new HashSet<BackupSection>(allowed ?? AllSections),
            Now));

    private static BackupPayload Payload(Fact[] facts) =>
        new(
            1,
            new Dictionary<BackupSection, SectionData>
            {
                [BackupSection.Favorites] = new(BackupSection.Favorites, facts)
            },
            new Dictionary<string, byte[]>());

    private static Fact Fact(
        string key,
        long updatedAtUtcMs,
        string deviceId,
        string json = "{}",
        bool deleted = false) =>
        new(key, json, updatedAtUtcMs, deviceId, deleted);
}
