using Microsoft.Data.Sqlite;
using OwnTV.Core.Files;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Core 1.0.73 LocalFileProgressStore parity: upsert/update, per-profile isolation, delete,
/// 90-day retention + prune, exact near-start/near-end thresholds, resume rules, FK cascade
/// (covered in MobileV58MigrationTests), cancellation and concurrent writes. Temp DBs only.
/// </summary>
public sealed class LocalFileProgressStoreTests
{
    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    [Fact]
    public async Task SaveAndObserve_UpsertUpdatesExistingRow()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await InsertProfileAsync(temp, "A", ct);
        var store = new LocalFileProgressStore(temp.Database);

        await store.SaveAsync(new LocalFileProgress(profileId, "/tmp/a.mkv", 1000, 10_000, 30_000, NowMs), ct);
        await store.SaveAsync(new LocalFileProgress(profileId, "/tmp/a.mkv", 1000, 20_000, 30_000, NowMs + 1), ct);

        var observed = await store.ObserveAsync(profileId, ct);
        Assert.Single(observed);
        Assert.Equal(20_000, observed["/tmp/a.mkv"].PositionMs);
        Assert.Equal(30_000, observed["/tmp/a.mkv"].DurationMs);
    }

    [Fact]
    public async Task Observe_IsIsolatedPerProfile()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileA = await InsertProfileAsync(temp, "A", ct);
        var profileB = await InsertProfileAsync(temp, "B", ct);
        var store = new LocalFileProgressStore(temp.Database);

        await store.SaveAsync(new LocalFileProgress(profileA, "/tmp/same.mkv", 1000, 10_000, 30_000, NowMs), ct);
        await store.SaveAsync(new LocalFileProgress(profileB, "/tmp/same.mkv", 1000, 25_000, 30_000, NowMs), ct);

        Assert.Equal(10_000, (await store.ObserveAsync(profileA, ct))["/tmp/same.mkv"].PositionMs);
        Assert.Equal(25_000, (await store.ObserveAsync(profileB, ct))["/tmp/same.mkv"].PositionMs);
    }

    [Fact]
    public async Task DeleteAndPrune_RemoveRows()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await InsertProfileAsync(temp, "A", ct);
        var store = new LocalFileProgressStore(temp.Database);
        var now = NowMs;

        await store.SaveAsync(new LocalFileProgress(profileId, "/tmp/fresh.mkv", 1000, 10_000, 30_000, now), ct);
        await store.SaveAsync(new LocalFileProgress(
            profileId, "/tmp/old.mkv", 1000, 10_000, 30_000, now - LocalFileProgressStore.RetentionMs - 1), ct);

        // Observe hides the expired row; the row itself is still stored until pruned.
        var observed = await store.ObserveAsync(profileId, ct);
        Assert.True(observed.ContainsKey("/tmp/fresh.mkv"));
        Assert.False(observed.ContainsKey("/tmp/old.mkv"));
        Assert.Equal(2L, await ScalarLongAsync(temp, "SELECT COUNT(*) FROM local_file_progress", ct));

        await store.PruneAsync(ct);
        Assert.Equal(1L, await ScalarLongAsync(temp, "SELECT COUNT(*) FROM local_file_progress", ct));

        await store.DeletedAsync(profileId, "/tmp/fresh.mkv", ct);
        Assert.Empty(await store.ObserveAsync(profileId, ct));
        Assert.Equal(0L, await ScalarLongAsync(temp, "SELECT COUNT(*) FROM local_file_progress", ct));
    }

    [Fact]
    public async Task Save_ThresholdsMatchCoreExactly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await InsertProfileAsync(temp, "A", ct);
        var store = new LocalFileProgressStore(temp.Database);
        var now = NowMs;

        // Position < 5000 ms: deleted instead of upserted.
        await store.SaveAsync(new LocalFileProgress(profileId, "/tmp/start-4999.mkv", 1000, 4_999, 30_000, now), ct);
        // Position == 5000 ms: kept.
        await store.SaveAsync(new LocalFileProgress(profileId, "/tmp/start-5000.mkv", 1000, 5_000, 30_000, now), ct);
        // Remaining < 2000 ms: deleted.
        await store.SaveAsync(new LocalFileProgress(profileId, "/tmp/end-1999.mkv", 1000, 28_001, 30_000, now), ct);
        // Remaining == 2000 ms: kept.
        await store.SaveAsync(new LocalFileProgress(profileId, "/tmp/end-2000.mkv", 1000, 28_000, 30_000, now), ct);

        var observed = await store.ObserveAsync(profileId, ct);
        Assert.False(observed.ContainsKey("/tmp/start-4999.mkv"));
        Assert.True(observed.ContainsKey("/tmp/start-5000.mkv"));
        Assert.False(observed.ContainsKey("/tmp/end-1999.mkv"));
        Assert.True(observed.ContainsKey("/tmp/end-2000.mkv"));
    }

    [Fact]
    public void ResumePosition_RequiresSameSizeAndRetention()
    {
        var now = NowMs;
        var fresh = new LocalFileProgress(1, "/tmp/a.mkv", 1000, 12_345, 30_000, now);
        var map = new Dictionary<string, LocalFileProgress> { ["/tmp/a.mkv"] = fresh };

        Assert.Equal(12_345, LocalFileProgressStore.ResumePosition(map, "/tmp/a.mkv", sizeBytes: 1000, nowMs: now));
        Assert.Null(LocalFileProgressStore.ResumePosition(map, "/tmp/a.mkv", sizeBytes: 2000, nowMs: now));
        Assert.Null(LocalFileProgressStore.ResumePosition(map, "/tmp/other.mkv", sizeBytes: 1000, nowMs: now));

        var expired = fresh with { UpdatedAt = now - LocalFileProgressStore.RetentionMs };
        var expiredMap = new Dictionary<string, LocalFileProgress> { ["/tmp/a.mkv"] = expired };
        Assert.Null(LocalFileProgressStore.ResumePosition(expiredMap, "/tmp/a.mkv", sizeBytes: 1000, nowMs: now));

        var boundary = fresh with { UpdatedAt = now - LocalFileProgressStore.RetentionMs + 1 };
        var boundaryMap = new Dictionary<string, LocalFileProgress> { ["/tmp/a.mkv"] = boundary };
        Assert.Equal(12_345, LocalFileProgressStore.ResumePosition(boundaryMap, "/tmp/a.mkv", sizeBytes: 1000, nowMs: now));
    }

    [Fact]
    public async Task Enqueue_EventuallyPersists()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await InsertProfileAsync(temp, "A", ct);
        var store = new LocalFileProgressStore(temp.Database);

        store.Enqueue(new LocalFileProgress(profileId, "/tmp/enqueued.mkv", 1000, 10_000, 30_000, NowMs));

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if ((await store.ObserveAsync(profileId, ct)).ContainsKey("/tmp/enqueued.mkv"))
            {
                return;
            }

            await Task.Delay(100, ct);
        }

        Assert.Fail("Enqueued progress never became observable.");
    }

    [Fact]
    public async Task ConcurrentSaves_AllPersist()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await InsertProfileAsync(temp, "A", ct);
        var store = new LocalFileProgressStore(temp.Database);
        var now = NowMs;

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            store.SaveAsync(new LocalFileProgress(profileId, $"/tmp/c{i}.mkv", 1000, 10_000 + i, 60_000, now), ct)));

        var observed = await store.ObserveAsync(profileId, ct);
        Assert.Equal(20, observed.Count);
    }

    [Fact]
    public async Task Save_WithCancelledToken_ThrowsAndWritesNothing()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var profileId = await InsertProfileAsync(temp, "A", TestContext.Current.CancellationToken);
        var store = new LocalFileProgressStore(temp.Database);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.SaveAsync(new LocalFileProgress(profileId, "/tmp/cancelled.mkv", 1000, 10_000, 30_000, NowMs), cts.Token));
        Assert.Empty(await store.ObserveAsync(profileId, TestContext.Current.CancellationToken));
    }

    private static async Task<long> InsertProfileAsync(TempMobileDatabase temp, string name, CancellationToken ct)
    {
        await using var connection = await temp.Database.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
            VALUES (@name, 0, 0, 0, 1); SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("@name", name);
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> ScalarLongAsync(TempMobileDatabase temp, string sql, CancellationToken ct)
    {
        await using var connection = await temp.Database.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }
}
