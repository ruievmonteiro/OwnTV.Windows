using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Wave 5 recordings: schedule/reminder/recording stores on Room tables, engine lifecycle
/// (scheduled → recording → completed/failed/refused), restart recovery, overlapping captures,
/// EPG-change resilience, reminder dedupe, recording rules + reminder DAO completeness, profile
/// cascades and local-file preservation.
/// </summary>
public sealed class MobileRecordingTests
{
    private static readonly DateTimeOffset Base = new(2026, 12, 11, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Schedules_ReminderAndCapture_ListRemove_LogoAndLeadRoundTrip()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        _ = await SeedProfileAsync(temp.Database);
        var schedules = new MobileRecordingScheduleStore(temp.Database);
        var ct = CancellationToken.None;
        var channelKey = sourceId + ":news#h1";

        var reminder = await schedules.AddAsync(new RecordingSchedule(
            0, channelKey, "News One", "Evening News", Base.ToUnixTimeMilliseconds(),
            Base.AddHours(1).ToUnixTimeMilliseconds(), LogoUrl: "https://img/news.png",
            CreatedAtUtcMs: 100, Capture: false, LeadMinutes: 5), ct);
        Assert.True(reminder.Id > 0);

        var capture = await schedules.AddAsync(new RecordingSchedule(
            0, channelKey, "News One", "Evening News", Base.ToUnixTimeMilliseconds(),
            Base.AddHours(1).ToUnixTimeMilliseconds(), CreatedAtUtcMs: 101, Capture: true, LeadMinutes: 0), ct);
        Assert.True(capture.Id < 0); // unified capture row, encoded id

        var listed = await schedules.ListAsync(ct);
        Assert.Equal(2, listed.Count);
        var listedReminder = listed.Single(s => !s.Capture);
        Assert.Equal(reminder.Id, listedReminder.Id);
        Assert.Equal("https://img/news.png", listedReminder.LogoUrl);
        Assert.Equal(channelKey, listedReminder.ChannelKey);
        var listedCapture = listed.Single(s => s.Capture);
        Assert.Equal(capture.Id, listedCapture.Id);
        Assert.Equal("https://img/news1.png", listedCapture.LogoUrl); // channel icon from catalog

        await schedules.RemoveAsync(reminder.Id, ct);
        Assert.Equal([capture.Id], (await schedules.ListAsync(ct)).Select(s => s.Id).ToArray());
        await schedules.RemoveAsync(capture.Id, ct);
        Assert.Empty(await schedules.ListAsync(ct));
    }

    [Fact]
    public async Task EngineLifecycle_ScheduledInvisibleToRecordingStore_ThenStartUpdateComplete_RefusedKeepsErrorText()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var schedules = new MobileRecordingScheduleStore(temp.Database);
        var recordings = new MobileRecordingStore(temp.Database);
        var ct = CancellationToken.None;
        var channelKey = sourceId + ":news#h1";
        var filePath = Path.Combine(Path.GetTempPath(), "owntv-tests", Guid.NewGuid().ToString("N") + ".ts");
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        try
        {
            var schedule = await schedules.AddAsync(new RecordingSchedule(
                0, channelKey, "News One", "Evening News", Base.ToUnixTimeMilliseconds(),
                Base.AddHours(1).ToUnixTimeMilliseconds(), Capture: true), ct);

            // Scheduled row exists but is not a recording yet (engine existence check must pass).
            Assert.Null(await recordings.GetByScheduleAsync(schedule.Id, ct));
            Assert.Empty(await recordings.ListAsync(ct));

            var started = await recordings.AddAsync(new LocalRecording(
                0, schedule.Id, channelKey, "News One", "Evening News", filePath,
                LocalRecordingState.Recording, Base.ToUnixTimeMilliseconds(),
                Base.AddHours(1).ToUnixTimeMilliseconds(), UpdatedAtUtcMs: Base.ToUnixTimeMilliseconds()), ct);
            Assert.True(started.Id > 0);
            Assert.Equal(schedule.Id, started.ScheduleId);

            var fetched = await recordings.GetByScheduleAsync(schedule.Id, ct);
            Assert.Equal(LocalRecordingState.Recording, fetched!.State);
            Assert.Single(await recordings.ListAsync(ct));

            await recordings.UpdateAsync(started with
            {
                State = LocalRecordingState.Completed,
                Bytes = 12345,
                UpdatedAtUtcMs = Base.AddHours(1).ToUnixTimeMilliseconds(),
            }, ct);
            fetched = await recordings.GetByScheduleAsync(schedule.Id, ct);
            Assert.Equal(LocalRecordingState.Completed, fetched!.State);
            Assert.Equal(12345, fetched.Bytes);

            // Refused capture: exact Windows state + free-text error survive via extension.
            var refusedSchedule = await schedules.AddAsync(new RecordingSchedule(
                0, channelKey, "News One", "Late News", Base.AddHours(2).ToUnixTimeMilliseconds(),
                Base.AddHours(3).ToUnixTimeMilliseconds(), Capture: true), ct);
            var refused = await recordings.AddAsync(new LocalRecording(
                0, refusedSchedule.Id, channelKey, "News One", "Late News", string.Empty,
                LocalRecordingState.Refused, Base.AddHours(2).ToUnixTimeMilliseconds(),
                Base.AddHours(3).ToUnixTimeMilliseconds(),
                Error: "Recording.Error.NoSpace", UpdatedAtUtcMs: Base.ToUnixTimeMilliseconds()), ct);
            var fetchedRefused = await recordings.GetByScheduleAsync(refusedSchedule.Id, ct);
            Assert.Equal(LocalRecordingState.Refused, fetchedRefused!.State);
            Assert.Equal("Recording.Error.NoSpace", fetchedRefused.Error);
            Assert.Equal(refused.Id, fetchedRefused.Id);
            _ = profileId;
        }
        finally
        {
            try { File.Delete(filePath); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ReminderDedupe_MarkOnce_IsOneShotAndSurvivesRestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "owntv-tests");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}-wave5.db");
        try
        {
            long reminderId;
            {
                var database = new MobileDatabase(path);
                await database.MigrateAsync();
                var sourceId = await SeedAsync(database);
                _ = await SeedProfileAsync(database);
                var schedules = new MobileRecordingScheduleStore(database);
                var reminder = await schedules.AddAsync(new RecordingSchedule(
                    0, sourceId + ":news#h1", "News One", "Evening News",
                    Base.ToUnixTimeMilliseconds(), Base.AddHours(1).ToUnixTimeMilliseconds()), CancellationToken.None);
                reminderId = reminder.Id;

                var store = new MobileRecordingStore(database);
                Assert.True(await store.MarkOnceAsync(reminderId, firedAtUtcMs: 1000));
                Assert.False(await store.MarkOnceAsync(reminderId, firedAtUtcMs: 2000));
            }

            SqliteConnection.ClearAllPools();
            var reopened = new MobileDatabase(path);
            await reopened.MigrateAsync();
            var reopenedStore = new MobileRecordingStore(reopened);
            Assert.False(await reopenedStore.MarkOnceAsync(reminderId, firedAtUtcMs: 3000)); // still fired after restart
            Assert.Single(await new MobileRecordingScheduleStore(reopened).ListAsync());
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

    [Fact]
    public async Task Restart_RunningRecordingAndSchedulesPersist()
    {
        var directory = Path.Combine(Path.GetTempPath(), "owntv-tests");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}-wave5run.db");
        try
        {
            long scheduleId;
            {
                var database = new MobileDatabase(path);
                await database.MigrateAsync();
                var sourceId = await SeedAsync(database);
                _ = await SeedProfileAsync(database);
                var schedules = new MobileRecordingScheduleStore(database);
                var schedule = await schedules.AddAsync(new RecordingSchedule(
                    0, sourceId + ":news#h1", "News One", "Evening News",
                    Base.ToUnixTimeMilliseconds(), Base.AddHours(1).ToUnixTimeMilliseconds(), Capture: true), CancellationToken.None);
                scheduleId = schedule.Id;
                var recordings = new MobileRecordingStore(database);
                await recordings.AddAsync(new LocalRecording(
                    0, scheduleId, sourceId + ":news#h1", "News One", "Evening News", "/tmp/x.ts",
                    LocalRecordingState.Recording, Base.ToUnixTimeMilliseconds(),
                    Base.AddHours(1).ToUnixTimeMilliseconds(), Bytes: 777,
                    UpdatedAtUtcMs: Base.ToUnixTimeMilliseconds()), CancellationToken.None);
            }

            SqliteConnection.ClearAllPools();
            var reopened = new MobileDatabase(path);
            await reopened.MigrateAsync();
            var store = new MobileRecordingStore(reopened);
            var persisted = await store.GetByScheduleAsync(scheduleId);
            Assert.Equal(LocalRecordingState.Recording, persisted!.State); // engine re-queues on start
            Assert.Equal(777, persisted.Bytes);
            Assert.Single(await new MobileRecordingScheduleStore(reopened).ListAsync());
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

    [Fact]
    public async Task OverlappingCapturesCoexist_EpgChangesAndSourceDeleteKeepRecordingsAndFiles()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var schedules = new MobileRecordingScheduleStore(temp.Database);
        var recordings = new MobileRecordingStore(temp.Database);
        var ct = CancellationToken.None;
        var channelKey = sourceId + ":news#h1";
        var filePath = Path.Combine(Path.GetTempPath(), "owntv-tests", Guid.NewGuid().ToString("N") + ".ts");
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllTextAsync(filePath, "capture-bytes");
        try
        {
            var first = await schedules.AddAsync(new RecordingSchedule(
                0, channelKey, "News One", "Overlap A", Base.ToUnixTimeMilliseconds(),
                Base.AddHours(2).ToUnixTimeMilliseconds(), Capture: true), ct);
            var second = await schedules.AddAsync(new RecordingSchedule(
                0, channelKey, "News One", "Overlap B", Base.AddMinutes(30).ToUnixTimeMilliseconds(),
                Base.AddHours(3).ToUnixTimeMilliseconds(), Capture: true), ct);
            Assert.NotEqual(first.Id, second.Id);

            var started = await recordings.AddAsync(new LocalRecording(
                0, first.Id, channelKey, "News One", "Overlap A", filePath, LocalRecordingState.Recording,
                Base.ToUnixTimeMilliseconds(), Base.AddHours(2).ToUnixTimeMilliseconds(),
                UpdatedAtUtcMs: Base.ToUnixTimeMilliseconds()), ct);
            await recordings.UpdateAsync(started with { State = LocalRecordingState.Completed, Bytes = 5 }, ct);

            // EPG programme disappears / shifts: reminder+recording snapshots are untouched.
            var reminder = await schedules.AddAsync(new RecordingSchedule(
                0, channelKey, "News One", "Reminder Show", Base.AddHours(4).ToUnixTimeMilliseconds(),
                Base.AddHours(5).ToUnixTimeMilliseconds()), ct);
            await using (var connection = await temp.Database.OpenAsync())
            {
                await using var shift = connection.Command("""
                    UPDATE epg_programmes SET startMs = startMs + 3600000 WHERE epgChannelId = 'news';
                    DELETE FROM epg_programmes WHERE epgChannelId = 'news';
                    """);
                await shift.ExecuteNonQueryAsync(ct);
            }

            Assert.Contains(await schedules.ListAsync(ct), s => s.Id == reminder.Id);
            Assert.Equal(LocalRecordingState.Completed,
                (await recordings.GetByScheduleAsync(first.Id, ct))!.State);
            Assert.True(File.Exists(filePath));

            // Source deletion: catalog cascades, recordings row + file remain (no FK to sources),
            // profile deletion cascades the rows but still never touches the file.
            await new MobileCatalogWriter(temp.Database).DeleteSourceAsync(sourceId, ct);
            Assert.NotNull(await recordings.GetByScheduleAsync(first.Id, ct));
            Assert.True(File.Exists(filePath));

            await using (var connection = await temp.Database.OpenAsync())
            {
                await using var deleteProfile = connection.Command("DELETE FROM profiles WHERE id = $id").Bind("$id", profileId);
                await deleteProfile.ExecuteNonQueryAsync(ct);
                Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM recordings"));
                Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM programme_reminders"));
            }

            Assert.True(File.Exists(filePath));
        }
        finally
        {
            try { File.Delete(filePath); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task RecordingRulesAndReminders_DaoCompleteness()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);
        var ct = CancellationToken.None;
        await using var connection = await temp.Database.OpenAsync();
        var channelId = await ScalarAsync(connection, "SELECT id FROM channels");

        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var ruleId = await RecordingDao.UpsertRuleAsync(conn, new RecordingRuleEntity
            {
                ProfileId = profileId,
                SourceId = sourceId,
                ChannelId = channelId,
                ChannelName = "News One",
                EpgChannelId = "news",
                Title = "Evening News",
                TitleKey = "evening news",
                Enabled = true,
                CreatedAt = 100,
            }, token);
            Assert.True(ruleId > 0);
            Assert.Single(await RecordingDao.ObserveRulesAsync(conn, profileId, token));

            var rule = await RecordingDao.FindRuleAsync(conn, profileId, channelId, "evening news", token);
            Assert.Equal(ruleId, rule!.Id);

            // Overlapping scheduled recordings window query (DAO).
            await RecordingDao.UpsertAsync(conn, new RecordingEntity
            {
                ProfileId = profileId, SourceId = sourceId, ChannelId = channelId, ChannelName = "News One",
                StreamUrl = "http://x/1", Title = "Evening News",
                ProgrammeStartMs = Base.ToUnixTimeMilliseconds(), ProgrammeStopMs = Base.AddHours(1).ToUnixTimeMilliseconds(),
                StartMs = Base.ToUnixTimeMilliseconds(), StopMs = Base.AddHours(1).ToUnixTimeMilliseconds(),
                Status = RecordingStatus.Scheduled, Failure = RecordingFailure.None,
                RuleId = ruleId, CreatedAt = 1, UpdatedAt = 1,
            }, token);
            var overlapping = await RecordingDao.OverlappingAsync(conn, sourceId,
                Base.AddMinutes(30).ToUnixTimeMilliseconds(), Base.AddHours(2).ToUnixTimeMilliseconds(), 0, token);
            Assert.Single(overlapping);

            var due = await RecordingDao.DueAtAsync(conn, Base.AddMinutes(30).ToUnixTimeMilliseconds(), token);
            Assert.Single(due);

            await RecordingDao.DeleteRuleAsync(conn,
                new RecordingRuleEntity { Id = ruleId }, token);
            Assert.Null(await RecordingDao.FindRuleAsync(conn, profileId, channelId, "evening news", token));

            // Reminder DAO lifecycle.
            var reminderId = await ReminderDao.UpsertAsync(conn, new ReminderEntity
            {
                ProfileId = profileId, ChannelId = channelId, ChannelName = "News One", EpgChannelId = "news",
                Title = "Evening News", StartMs = Base.AddHours(3).ToUnixTimeMilliseconds(),
                StopMs = Base.AddHours(4).ToUnixTimeMilliseconds(), LeadMinutes = 5, CreatedAt = 1,
            }, token);
            Assert.Equal(reminderId, (await ReminderDao.GetByIdAsync(conn, reminderId, token))!.Id);
            Assert.Equal(1, await ReminderDao.DeleteEndedAsync(conn, Base.AddHours(5).ToUnixTimeMilliseconds(), token));
            Assert.Null(await ReminderDao.GetByIdAsync(conn, reminderId, token));
        }, ct);
    }

    [Fact]
    public async Task MigrationV5ToV6_OnPopulatedDatabase_PreservesWaves0To4Data()
    {
        var directory = Path.Combine(Path.GetTempPath(), "owntv-tests");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}-wave5mig.db");
        try
        {
            long profileId;
            {
                var database = new MobileDatabase(path);
                await database.MigrateAsync();
                var sourceId = await SeedAsync(database);
                await new MobileVodWriter(database).UpsertSourceAsync(
                    sourceId, "P",
                    [new VodTitle(new VodKey(sourceId, "movie:1"), VodKind.Movie, "Alpha Movie", "Action", "http://x/a.mp4")],
                    [],
                    CancellationToken.None,
                    prune: false);
                profileId = await SeedProfileAsync(database);
                var store = new MobileVodLibraryStore(database);
                await store.SetFavoriteAsync(profileId, VodKind.Movie,
                    new VodKey(sourceId, "movie:1").Value, favorite: true);
                var epg = new MobileEpgStore(database);
                await epg.ApplyAsync(sourceId, new EpgBatch(
                [
                    new Programme("news", Base, Base.AddHours(1), "Evening News", null, "http://catchup/n", sourceId),
                ], Base), CancellationToken.None);

                // Roll the file back to a v5 shape: drop v6 tables, stamp version 5.
                await using var connection = await database.OpenAsync();
                foreach (var sql in new[]
                {
                    "DROP TABLE IF EXISTS windows_recording_extensions;",
                    "DROP TABLE IF EXISTS windows_reminder_extensions;",
                    "DROP TABLE IF EXISTS windows_reminder_fired;",
                    "PRAGMA user_version = 5;",
                })
                {
                    await using var command = connection.Command(sql);
                    await command.ExecuteNonQueryAsync();
                }
            }

            SqliteConnection.ClearAllPools();
            var reopened = new MobileDatabase(path);
            await reopened.MigrateAsync();

            await using var verify = await reopened.OpenAsync();
            Assert.Equal(MobileDatabase.SchemaVersion, await ScalarAsync(verify, "PRAGMA user_version"));
            Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM sources"));
            Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM channels"));
            Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM movies"));
            Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM epg_programmes"));
            Assert.Equal(1L, await ScalarAsync(verify, "SELECT COUNT(*) FROM favorites"));
            Assert.Equal(1L, await ScalarAsync(verify,
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='windows_reminder_fired'"));

            // v6 stores work immediately on the migrated file.
            var schedules = new MobileRecordingScheduleStore(reopened);
            var schedule = await schedules.AddAsync(new RecordingSchedule(
                0, (await ScalarAsync(verify, "SELECT id FROM sources")) + ":news#h1", "News One", "Evening News",
                Base.ToUnixTimeMilliseconds(), Base.AddHours(1).ToUnixTimeMilliseconds(), Capture: true));
            Assert.True(schedule.Id < 0);
            _ = profileId;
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

    [Fact]
    public async Task NegativeCaptureId_DoesNotCollideWithReminderId_RemoveIsolated()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        _ = await SeedProfileAsync(temp.Database);
        var schedules = new MobileRecordingScheduleStore(temp.Database);
        var ct = CancellationToken.None;
        var channelKey = sourceId + ":news#h1";

        var reminder = await schedules.AddAsync(new RecordingSchedule(
            0, channelKey, "News One", "Reminder", Base.ToUnixTimeMilliseconds(),
            Base.AddHours(1).ToUnixTimeMilliseconds()), ct);
        var capture = await schedules.AddAsync(new RecordingSchedule(
            0, channelKey, "News One", "Capture", Base.ToUnixTimeMilliseconds(),
            Base.AddHours(1).ToUnixTimeMilliseconds(), Capture: true), ct);

        // Fresh tables: reminder row 1 and recording row 1 coexist via the sign encoding.
        Assert.Equal(1, reminder.Id);
        Assert.Equal(-1, capture.Id);
        Assert.Equal(2, (await schedules.ListAsync(ct)).Count);

        await schedules.RemoveAsync(capture.Id, ct);
        Assert.Equal([reminder.Id], (await schedules.ListAsync(ct)).Select(s => s.Id).ToArray());

        await schedules.RemoveAsync(reminder.Id, ct);
        Assert.Empty(await schedules.ListAsync(ct));
    }

    [Fact]
    public async Task RestartBeforeScheduledStart_RemainsScheduled_ThenStartsOnSameRow()
    {
        var directory = Path.Combine(Path.GetTempPath(), "owntv-tests");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}-wave5pre.db");
        try
        {
            long scheduleId;
            long sourceId;
            {
                var database = new MobileDatabase(path);
                await database.MigrateAsync();
                sourceId = await SeedAsync(database);
                _ = await SeedProfileAsync(database);
                var schedules = new MobileRecordingScheduleStore(database);
                var schedule = await schedules.AddAsync(new RecordingSchedule(
                    0, sourceId + ":news#h1", "News One", "Future News",
                    Base.AddHours(5).ToUnixTimeMilliseconds(), Base.AddHours(6).ToUnixTimeMilliseconds(),
                    Capture: true), CancellationToken.None);
                scheduleId = schedule.Id;
            }

            SqliteConnection.ClearAllPools();
            var reopened = new MobileDatabase(path);
            await reopened.MigrateAsync();
            var reopenedSchedules = new MobileRecordingScheduleStore(reopened);
            var recordings = new MobileRecordingStore(reopened);
            var listed = Assert.Single(await reopenedSchedules.ListAsync());
            Assert.Equal(scheduleId, listed.Id);
            Assert.Null(await recordings.GetByScheduleAsync(scheduleId)); // still scheduled, not started
            Assert.Empty(await recordings.ListAsync());

            var started = await recordings.AddAsync(new LocalRecording(
                0, scheduleId, sourceId + ":news#h1", "News One", "Future News", "/tmp/future.ts",
                LocalRecordingState.Recording, Base.AddHours(5).ToUnixTimeMilliseconds(),
                Base.AddHours(6).ToUnixTimeMilliseconds(), UpdatedAtUtcMs: Base.ToUnixTimeMilliseconds()));
            Assert.Equal(-scheduleId, started.Id); // same unified row, identity preserved
            Assert.Equal(LocalRecordingState.Recording,
                (await recordings.GetByScheduleAsync(scheduleId))!.State);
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

    [Fact]
    public async Task CancellationReport_PreservesStoppedEarlyErrorAndFailedState()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedAsync(temp.Database);
        _ = await SeedProfileAsync(temp.Database);
        var schedules = new MobileRecordingScheduleStore(temp.Database);
        var recordings = new MobileRecordingStore(temp.Database);
        var ct = CancellationToken.None;
        var channelKey = sourceId + ":news#h1";

        var schedule = await schedules.AddAsync(new RecordingSchedule(
            0, channelKey, "News One", "Evening News", Base.ToUnixTimeMilliseconds(),
            Base.AddHours(1).ToUnixTimeMilliseconds(), Capture: true), ct);
        var started = await recordings.AddAsync(new LocalRecording(
            0, schedule.Id, channelKey, "News One", "Evening News", "/tmp/cancelled.ts",
            LocalRecordingState.Recording, Base.ToUnixTimeMilliseconds(),
            Base.AddHours(1).ToUnixTimeMilliseconds(), UpdatedAtUtcMs: Base.ToUnixTimeMilliseconds()), ct);

        // Engine cancellation path reports Failed + RecordingErrors.StoppedEarly through UpdateAsync.
        await recordings.UpdateAsync(started with
        {
            State = LocalRecordingState.Failed,
            Error = "Recording.Error.StoppedEarly",
            Bytes = 42,
        }, ct);

        var fetched = await recordings.GetByScheduleAsync(schedule.Id, ct);
        Assert.Equal(LocalRecordingState.Failed, fetched!.State);
        Assert.Equal("Recording.Error.StoppedEarly", fetched.Error);
        Assert.Equal(42, fetched.Bytes);
        Assert.Equal(started.Id, fetched.Id);
    }

    private static async Task<long> SeedAsync(MobileDatabase database)
    {
        var descriptor = new CatalogSourceDescriptor(
            "P", "m3u", "https://x.test/list.m3u", "https://x.test/list.m3u", PreserveProviderConfig: true);
        var result = await MobileCatalogUnitOfWork.PromoteSourceAsync(
            database,
            descriptor,
            liveChannels:
            [
                new CatalogChannelDraft("news#h1", "News One", "News", "http://x/1", "https://img/news1.png", false, EpgChannelId: "news"),
            ],
            ct: CancellationToken.None,
            preserveProviderConfig: true);
        return result.SourceId;
    }

    private static async Task<long> SeedProfileAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("INSERT INTO profiles(name,avatarColor,avatarId,isKids,createdAt) VALUES('P',0,0,0,1) RETURNING id");
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }
}
