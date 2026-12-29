using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Wave 4 final verification: Europe/Lisbon DST semantics over epoch-ms storage, exact interval
/// boundaries, concurrent-update protection (per-source serialization + fetched-at stamp), feed
/// integrity (negative-id isolation, delete isolation, orphan cleanup, restart persistence) and
/// contentHash compatibility.
/// </summary>
public sealed class MobileEpgVerificationTests
{
    private static readonly TimeZoneInfo Lisbon = TimeZoneInfo.FindSystemTimeZoneById("Europe/Lisbon");
    private static readonly DateTimeOffset Dec11NoonUtc = new(DateTimeOffset.UtcNow.Year, DateTimeOffset.UtcNow.Month, DateTimeOffset.UtcNow.Day, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Lisbon_SpringForward_ChainedProgrammesAcrossTheGap()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var store = new MobileEpgStore(temp.Database);
        var ct = CancellationToken.None;

        // 2027-03-28: Lisbon jumps 01:00 -> 02:00 (UTC+0 -> UTC+1).
        var aStart = new DateTimeOffset(2027, 3, 28, 0, 0, 0, TimeSpan.Zero);       // 00:00 local
        var aStop = new DateTimeOffset(2027, 3, 28, 1, 0, 0, TimeSpan.Zero);        // 01:00 local, jump instant
        var bStart = new DateTimeOffset(2027, 3, 28, 2, 0, 0, TimeSpan.FromHours(1)); // 02:00 local == aStop instant
        var bStop = new DateTimeOffset(2027, 3, 28, 3, 0, 0, TimeSpan.FromHours(1));
        Assert.Equal(aStop, bStart);
        Assert.Equal("02:00", TimeZoneInfo.ConvertTime(bStart, Lisbon).ToString("HH:mm"));

        await store.ApplyAsync(11, new EpgBatch(
        [
            new Programme("news", aStart, aStop, "Before Jump", null, null, 11),
            new Programme("news", bStart, bStop, "After Jump", null, null, 11),
        ], FetchedAtUtc: aStart), ct);

        await using var connection = await temp.Database.OpenAsync();
        var midA = aStart.AddMinutes(30).ToUnixTimeMilliseconds();
        var upcoming = await EpgDao.UpcomingAsync(connection, "news", midA, limit: 1, ct);
        Assert.Equal("Before Jump", Assert.Single(upcoming).Title);

        // Exactly at the jump: A has ended (stop <= now), B is current/next.
        var jump = aStop.ToUnixTimeMilliseconds();
        var previous = await EpgDao.PreviousProgrammeAsync(connection, "news", jump, ct);
        Assert.Equal("Before Jump", previous!.Title);
        upcoming = await EpgDao.UpcomingAsync(connection, "news", jump, limit: 1, ct);
        Assert.Equal("After Jump", Assert.Single(upcoming).Title);
    }

    [Fact]
    public async Task Lisbon_FallBack_RepeatedHourProgrammeSpansBothOccurrences()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var store = new MobileEpgStore(temp.Database);
        var ct = CancellationToken.None;

        // 2027-10-31: Lisbon falls back 02:00 -> 01:00 (UTC+1 -> UTC+0); 01:15-01:45 occurs twice.
        var start = new DateTimeOffset(2027, 10, 31, 1, 15, 0, TimeSpan.FromHours(1)); // 00:15Z, first 01:15
        var stop = new DateTimeOffset(2027, 10, 31, 1, 45, 0, TimeSpan.Zero);          // 01:45Z, second 01:45
        Assert.Equal(TimeSpan.FromMinutes(90), stop - start);

        await store.ApplyAsync(12, new EpgBatch(
        [
            new Programme("news", start, stop, "Repeated Hour", null, null, 12),
        ], FetchedAtUtc: start), ct);

        await using var connection = await temp.Database.OpenAsync();
        // First occurrence 01:30 local (00:30Z) and second occurrence 01:30 local (01:30Z): both current.
        foreach (var instant in new[]
        {
            new DateTimeOffset(2027, 10, 31, 0, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2027, 10, 31, 1, 30, 0, TimeSpan.Zero),
        })
        {
            var upcoming = await EpgDao.UpcomingAsync(connection, "news", instant.ToUnixTimeMilliseconds(), limit: 1, ct);
            Assert.Equal("Repeated Hour", Assert.Single(upcoming).Title);
            Assert.Equal("01:30", TimeZoneInfo.ConvertTime(instant, Lisbon).ToString("HH:mm"));
        }

        var after = await EpgDao.PreviousProgrammeAsync(connection, "news", stop.ToUnixTimeMilliseconds(), ct);
        Assert.Equal("Repeated Hour", after!.Title);
    }

    [Fact]
    public async Task WindowBoundaries_AndMidnightCrossing_AreExact()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var store = new MobileEpgStore(temp.Database);
        var query = new MobileProgrammeQuery(temp.Database);
        var ct = CancellationToken.None;
        var day = Dec11NoonUtc.AddHours(-12);

        await store.ApplyAsync(14, new EpgBatch(
        [
            new Programme("news", day.AddHours(10), day.AddHours(11), "Ten", null, null, 14),
            new Programme("news", day.AddHours(11), day.AddHours(12), "Eleven", null, null, 14),
        ], FetchedAtUtc: day), ct);
        await store.ApplyAsync(13, new EpgBatch(
        [
            new Programme("late", day.AddHours(23), day.AddDays(1).AddHours(1), "Past Midnight", null, null, 13),
        ], FetchedAtUtc: day), ct);

        // [11:00, 12:00) contains Eleven only; [09:00, 11:00) contains Ten only (start < to is strict).
        var atEleven = await query.ListAsync(new GuideWindow(["news"], day.AddHours(11), day.AddHours(12)), ct);
        Assert.Equal(["Eleven"], atEleven.Select(p => p.Title).ToArray());
        var beforeEleven = await query.ListAsync(new GuideWindow(["news"], day.AddHours(9), day.AddHours(11)), ct);
        Assert.Equal(["Ten"], beforeEleven.Select(p => p.Title).ToArray());

        // Midnight-crossing programme: visible in the next day's early window, not when ending at its start.
        var afterMidnight = await query.ListAsync(
            new GuideWindow(["late"], day.AddDays(1), day.AddDays(1).AddHours(2)), ct);
        Assert.Equal(["Past Midnight"], afterMidnight.Select(p => p.Title).ToArray());
        var beforeStart = await query.ListAsync(
            new GuideWindow(["late"], day.AddHours(20), day.AddHours(23)), ct);
        Assert.Empty(beforeStart);
    }

    [Fact]
    public async Task ConcurrentUpdates_StaleBatchFinishingLaterCannotOverwriteNewer()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var store = new MobileEpgStore(temp.Database);
        var ct = CancellationToken.None;
        var start = Dec11NoonUtc;
        var stop = start.AddHours(1);

        var newer = new EpgBatch([new Programme("news", start, stop, "New Title", null, null, 21)],
            FetchedAtUtc: start.AddMinutes(10));
        var older = new EpgBatch([new Programme("news", start, stop, "Old Title", null, null, 21)],
            FetchedAtUtc: start);

        Assert.Equal(1, await store.ApplyAsync(21, newer, ct));
        Assert.Equal(0, await store.ApplyAsync(21, older, ct)); // stale: skipped entirely

        await using var connection = await temp.Database.OpenAsync();
        Assert.Equal("New Title", Assert.Single(await Rows(connection, "SELECT title FROM epg_programmes WHERE sourceId=21")));
        Assert.Equal(start.AddMinutes(10),
            await new MobileEpgStore(temp.Database).LastUpdatedAsync(ct));

        // Parallel distinct programmes with the same fetched-at both land regardless of order
        // (the guard only rejects strictly older batches); prune stays safe.
        var batchA = new EpgBatch([new Programme("chan-a", start, stop, "A Show", null, null, 22)],
            FetchedAtUtc: start.AddMinutes(20));
        var batchB = new EpgBatch([new Programme("chan-b", start, stop, "B Show", null, null, 22)],
            FetchedAtUtc: start.AddMinutes(20));
        var results = await Task.WhenAll(
            Task.Run(() => store.ApplyAsync(22, batchA, CancellationToken.None)),
            Task.Run(() => store.ApplyAsync(22, batchB, CancellationToken.None)));
        Assert.Equal(2, results.Sum());
        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM epg_programmes WHERE sourceId=22"));

        // A later-arriving stale batch for one channel does not disturb the other.
        var staleA = new EpgBatch([new Programme("chan-a", start, stop, "A Stale", null, null, 22)],
            FetchedAtUtc: start.AddMinutes(5));
        Assert.Equal(0, await store.ApplyAsync(22, staleA, ct));
        Assert.Equal("A Show", Assert.Single(await Rows(connection,
            "SELECT title FROM epg_programmes WHERE sourceId=22 AND epgChannelId='chan-a'")));
    }

    [Fact]
    public async Task FeedIntegrity_NegativeIdIsolation_DeleteIsolation_OrphanCleanup_Restart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "owntv-tests");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}-wave4feed.db");
        var ct = CancellationToken.None;
        try
        {
            long feedOneId;
            long feedTwoId;
            {
                var database = new MobileDatabase(path);
                await database.MigrateAsync();
                var feeds = new MobileEpgFeedStore(database);
                var store = new MobileEpgStore(database);
                var first = await feeds.AddAsync("One", "https://epg.test/1.xml", null, ct: ct);
                var second = await feeds.AddAsync("Two", "https://epg.test/2.xml", null, ct: ct);
                feedOneId = first.Id;
                feedTwoId = second.Id;
                Assert.Equal(-1, first.Id);
                Assert.Equal(-2, second.Id);

                await store.ApplyAsync(9, new EpgBatch(
                [
                    new Programme("news", Dec11NoonUtc, Dec11NoonUtc.AddHours(1), "Source News", null, null, 9),
                ], Dec11NoonUtc), ct);
                await store.ApplyAsync(first.Id, new EpgBatch(
                [
                    new Programme("news", Dec11NoonUtc, Dec11NoonUtc.AddHours(1), "Feed One News", null, null, first.Id),
                ], Dec11NoonUtc), ct);
                await store.ApplyAsync(second.Id, new EpgBatch(
                [
                    new Programme("sports", Dec11NoonUtc, Dec11NoonUtc.AddHours(1), "Feed Two Sports", null, null, second.Id),
                ], Dec11NoonUtc), ct);

                // contentHash is 0 by design and dedupe is by natural key: re-apply is idempotent.
                var again = await store.ApplyAsync(first.Id, new EpgBatch(
                [
                    new Programme("news", Dec11NoonUtc, Dec11NoonUtc.AddHours(1), "Feed One News", null, null, first.Id),
                ], Dec11NoonUtc.AddMinutes(1)), ct);
                Assert.Equal(1, again);

                await using var connection = await database.OpenAsync();
                Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM epg_programmes WHERE sourceId={first.Id}"));
                Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM epg_programmes WHERE sourceId={second.Id}"));
                Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM epg_programmes WHERE sourceId=9"));
                Assert.Equal(0L, await ScalarAsync(connection,
                    $"SELECT COUNT(*) FROM epg_programmes WHERE sourceId={first.Id} AND contentHash <> 0"));

                // Deleting feed one removes only its programmes/channels.
                await feeds.RemoveAsync(first.Id, ct);
                Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM epg_programmes WHERE sourceId={first.Id}"));
                Assert.Equal(0L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM epg_channels WHERE sourceId={first.Id}"));
                Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM epg_programmes WHERE sourceId={second.Id}"));
                Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM epg_programmes WHERE sourceId=9"));
            }

            SqliteConnection.ClearAllPools();
            var reopened = new MobileDatabase(path);
            await reopened.MigrateAsync();
            var reopenedFeeds = new MobileEpgFeedStore(reopened);
            Assert.Equal([feedTwoId], (await reopenedFeeds.ListAsync(ct)).Select(f => f.Id).ToArray());
            var query = new MobileProgrammeQuery(reopened, reopenedFeeds);
            var items = new List<Programme>();
            await foreach (var programme in query.StreamAsync(
                new GuideWindow(["news", "sports"], Dec11NoonUtc.AddHours(-1), Dec11NoonUtc.AddHours(2)), ct))
            {
                items.Add(programme);
            }

            Assert.Equal(["Feed Two Sports", "Source News"],
                items.Select(p => p.Title).OrderBy(t => t, StringComparer.Ordinal).ToArray());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch (IOException) { }
            }
        }
    }

    private static async Task<List<string>> Rows(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }
}
