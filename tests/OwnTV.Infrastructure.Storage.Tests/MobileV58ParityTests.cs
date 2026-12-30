using Microsoft.Data.Sqlite;
using OwnTV.Core.Files;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Integrated Room v58 parity (Core 1.0.73): structural expectations against the 58.json
/// reference, populated v7 -> v8 migration with data preservation, schema heal on the migrated
/// database, and LocalFileProgressStore behavior on the migrated file. Temp DBs only.
/// </summary>
public sealed class MobileV58ParityTests
{
    private static readonly string[] ExpectedNonUniqueIndexes =
    [
        "index_channels_epgChannelId", "index_channels_sourceId_nameKey", "index_channels_categoryId_nameKey",
        "index_channels_sourceId_sortOrder_name", "index_channels_categoryId_sortOrder_name",
        "index_channels_sourceId_number",
        "index_movies_nameKey", "index_movies_sourceId_nameKey", "index_movies_categoryId_nameKey",
        "index_movies_sourceId_sortOrder_name", "index_movies_categoryId_sortOrder_name",
        "index_movies_sourceId_rating_name", "index_movies_categoryId_rating_name",
        "index_movies_sourceId_addedAt_sortOrder", "index_movies_categoryId_addedAt_sortOrder",
        "index_movies_sourceId_titleSignature_parsedYear",
        "index_series_nameKey", "index_series_sourceId_nameKey", "index_series_categoryId_nameKey",
        "index_series_sourceId_sortOrder_name", "index_series_categoryId_sortOrder_name",
        "index_series_sourceId_rating_name", "index_series_categoryId_rating_name",
        "index_series_sourceId_addedAt_sortOrder", "index_series_categoryId_addedAt_sortOrder",
        "index_series_sourceId_titleSignature_parsedYear",
        "index_epg_programmes_epgChannelId_startMs", "index_epg_programmes_stopMs",
        "index_epg_programmes_startMs_stopMs",
        "index_epg_channels_sourceId", "index_epg_channels_normName",
    ];

    [Fact]
    public async Task FreshDatabase_MatchesRoom58StructuralExpectations()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync(ct);

        Assert.Equal(8L, await ScalarLongAsync(connection, "PRAGMA user_version", ct));
        Assert.Equal("58", await ScalarStringAsync(connection,
            "SELECT value FROM windows_meta WHERE key='core_reference_version'", ct));
        Assert.Equal("d58236ae6447eccb84108a174d452697", await ScalarStringAsync(connection,
            "SELECT value FROM windows_meta WHERE key='core_reference_identity_hash'", ct));

        // local_file_progress: exact columns/types/nullability/PK positions from 58.json.
        var columns = new List<(string, string, long, long)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info(`local_file_progress`);";
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                columns.Add((reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt64(5)));
            }
        }

        Assert.Equal(
        [
            ("profileId", "INTEGER", 1L, 1L),
            ("path", "TEXT", 1L, 2L),
            ("sizeBytes", "INTEGER", 1L, 0L),
            ("positionMs", "INTEGER", 1L, 0L),
            ("durationMs", "INTEGER", 1L, 0L),
            ("updatedAt", "INTEGER", 1L, 0L),
        ],
        columns);

        // FK: exactly the profiles cascade from 58.json.
        var foreignKeys = new List<(string, string, string, string)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA foreign_key_list(`local_file_progress`);";
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                foreignKeys.Add((reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(6)));
            }
        }

        Assert.Equal([("profiles", "profileId", "id", "CASCADE")], foreignKeys);

        // FTS tables expected by the reference schema are present with content targets.
        foreach (var (table, content) in new[]
        {
            ("channels_fts", "channels"), ("movies_fts", "movies"),
            ("series_fts", "series"), ("episodes_fts", "episodes"),
        })
        {
            var sql = await ScalarStringAsync(connection,
                $"SELECT sql FROM sqlite_master WHERE type='table' AND name='{table}'", ct);
            Assert.NotNull(sql);
            Assert.Contains("USING FTS4", sql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"content=`{content}`", sql);
        }

        // Every non-unique index the Core heal list expects exists; a unique index spot-check.
        foreach (var index in ExpectedNonUniqueIndexes)
        {
            Assert.True(await IndexExistsAsync(connection, index, ct), $"missing index {index}");
        }

        Assert.True(await IndexExistsAsync(connection, "index_channels_sourceId_remoteId", ct));
        Assert.Equal("ok", await ScalarStringAsync(connection, "PRAGMA integrity_check", ct));
        Assert.Equal(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check", ct));
    }

    [Fact]
    public async Task PopulatedV7Database_MigratesToV58_StoreWorksAndHealRestoresDrift()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        long profileA;
        long profileB;
        await using (var connection = await temp.Database.OpenAsync(ct))
        {
            await ExecAsync(connection, """
                INSERT INTO sources (`id`, `name`, `type`, `url`, `syncLive`, `syncMovies`, `syncSeries`,
                    `hlsSupported`, `preferHls`, `livePrerollSecs`, `liveLatencyCustomSecs`, `maxConnections`,
                    `maxConnectionsProbedAt`, `createdAt`)
                VALUES (1, 'Playlist', 'M3U', 'http://example.test/list.m3u', 1, 1, 1, 0, 0, -1, -1, 0, 0, 1)
                """, ct);
            profileA = await ScalarLongAsync(connection, """
                INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
                VALUES ('A', 0, 0, 0, 1); SELECT last_insert_rowid();
                """, ct);
            profileB = await ScalarLongAsync(connection, """
                INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
                VALUES ('B', 0, 0, 0, 2); SELECT last_insert_rowid();
                """, ct);
            await ExecAsync(connection,
                "INSERT INTO favorites (`profileId`, `mediaType`, `itemId`, `addedAt`) VALUES (@p, 'MOVIE', 42, 7)",
                ct, ("@p", profileA));
            await ExecAsync(connection, """
                INSERT INTO playback_progress (`profileId`, `mediaType`, `itemId`, `positionMs`, `durationMs`, `updatedAt`)
                VALUES (@p, 'MOVIE', 42, 111, 222, 333)
                """, ct, ("@p", profileA));
            await ExecAsync(connection,
                "INSERT INTO windows_meta (`key`, `value`) VALUES ('probe', 'keep-me') " +
                "ON CONFLICT(`key`) DO UPDATE SET `value` = excluded.`value`", ct);
            await ExecAsync(connection,
                "INSERT INTO epg_programmes (`sourceId`, `epgChannelId`, `startMs`, `stopMs`, `title`) " +
                "VALUES (1, 'ch1', @start, @stop, 'News')",
                ct, ("@start", now - 3_600_000), ("@stop", now + 7_200_000));

            // Roll back to a v7-shaped file (pre-v58), as an upgraded user database would look.
            await ExecAsync(connection, "DROP TABLE `local_file_progress`", ct);
            await ExecAsync(connection, """
                UPDATE windows_meta SET
                    value = CASE key
                        WHEN 'core_reference_version' THEN '57'
                        WHEN 'core_reference_identity_hash' THEN 'da12474fdb9815f56bde8a16207cb262'
                        WHEN 'windows_schema_version' THEN '7'
                        ELSE value END
                WHERE key IN ('core_reference_version', 'core_reference_identity_hash', 'windows_schema_version')
                """, ct);
            await ExecAsync(connection, "PRAGMA user_version = 7", ct);
        }

        await temp.Database.MigrateAsync(ct);

        await using (var connection = await temp.Database.OpenAsync(ct))
        {
            Assert.Equal(8L, await ScalarLongAsync(connection, "PRAGMA user_version", ct));
            Assert.Equal(2L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM profiles", ct));
            Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM favorites", ct));
            Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM playback_progress", ct));
            Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM epg_programmes", ct));
            Assert.Equal("keep-me", await ScalarStringAsync(connection,
                "SELECT value FROM windows_meta WHERE key='probe'", ct));
            Assert.Equal("58", await ScalarStringAsync(connection,
                "SELECT value FROM windows_meta WHERE key='core_reference_version'", ct));
            Assert.Equal("ok", await ScalarStringAsync(connection, "PRAGMA integrity_check", ct));
            Assert.Equal(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check", ct));
        }

        // Store integration on the migrated database (profile isolation + resume).
        var store = new LocalFileProgressStore(temp.Database);
        await store.SaveAsync(new LocalFileProgress(profileA, "/tmp/a.mkv", 1000, 10_000, 30_000, now), ct);
        await store.SaveAsync(new LocalFileProgress(profileB, "/tmp/a.mkv", 1000, 25_000, 30_000, now), ct);
        var observedA = await store.ObserveAsync(profileA, ct);
        Assert.Equal(10_000, LocalFileProgressStore.ResumePosition(observedA, "/tmp/a.mkv", 1000, now));
        Assert.Null(LocalFileProgressStore.ResumePosition(observedA, "/tmp/a.mkv", 999, now));

        // Heal on the migrated database: drop an FTS table and a non-unique index, then migrate.
        await using (var connection = await temp.Database.OpenAsync(ct))
        {
            await ExecAsync(connection, "DROP INDEX `index_channels_sourceId_number`", ct);
            await ExecAsync(connection, "DROP TABLE `movies_fts`", ct);
        }

        await temp.Database.MigrateAsync(ct);

        await using (var connection = await temp.Database.OpenAsync(ct))
        {
            Assert.True(await IndexExistsAsync(connection, "index_channels_sourceId_number", ct));
            Assert.Equal(1L, await ScalarLongAsync(connection,
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='movies_fts'", ct));
            Assert.Equal(2L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM profiles", ct));
            Assert.Equal(2L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM local_file_progress", ct));
            Assert.Equal("ok", await ScalarStringAsync(connection, "PRAGMA integrity_check", ct));
        }

        // Reopen with a fresh handle and migrate again: stable and idempotent.
        SqliteConnection.ClearAllPools();
        var reopened = new MobileDatabase(temp.Path);
        await reopened.MigrateAsync(ct);
        await using var verify = await reopened.OpenAsync(ct);
        Assert.Equal(8L, await ScalarLongAsync(verify, "PRAGMA user_version", ct));
        Assert.Equal(2L, await ScalarLongAsync(verify, "SELECT COUNT(*) FROM profiles", ct));
        Assert.Equal(2L, await ScalarLongAsync(verify, "SELECT COUNT(*) FROM local_file_progress", ct));
    }

    private static async Task<bool> IndexExistsAsync(SqliteConnection connection, string index, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name=@name;";
        command.Parameters.AddWithValue("@name", index);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct),
            System.Globalization.CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ScalarStringAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(ct) as string;
    }

    private static async Task ExecAsync(
        SqliteConnection connection, string sql, CancellationToken ct,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
