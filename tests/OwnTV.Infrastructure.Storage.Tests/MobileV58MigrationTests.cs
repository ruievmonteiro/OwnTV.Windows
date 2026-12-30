using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Room v57 -> v58 reference alignment (Core 1.0.73): the additive
/// <c>local_file_progress</c> table, meta stamping only after migration, idempotency and
/// FK cascade. Temporary databases only; the real user database is never touched.
/// </summary>
public sealed class MobileV58MigrationTests
{
    private const string V58IdentityHash = "d58236ae6447eccb84108a174d452697";
    private const string V57IdentityHash = "da12474fdb9815f56bde8a16207cb262";

    [Fact]
    public async Task FreshFile_HasV58TableMetaAndIntegrity()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();

        await using var connection = await temp.Database.OpenAsync(ct);
        Assert.Equal(MobileDatabase.SchemaVersion, await ScalarLongAsync(connection, "PRAGMA user_version", ct));
        Assert.Equal(8L, await ScalarLongAsync(connection, "PRAGMA user_version", ct));
        Assert.Equal("58", await ScalarStringAsync(connection,
            "SELECT value FROM windows_meta WHERE key='core_reference_version'", ct));
        Assert.Equal(V58IdentityHash, await ScalarStringAsync(connection,
            "SELECT value FROM windows_meta WHERE key='core_reference_identity_hash'", ct));
        Assert.Equal("8", await ScalarStringAsync(connection,
            "SELECT value FROM windows_meta WHERE key='windows_schema_version'", ct));
        Assert.Equal("ok", await ScalarStringAsync(connection, "PRAGMA integrity_check", ct));
        Assert.Equal(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check", ct));

        var columns = new List<(string Name, string Type, long NotNull, long Pk)>();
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
    }

    [Fact]
    public async Task Migrate_FromV7_PreservesDataAndStampsV58AfterMigrating()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();

        await using (var connection = await temp.Database.OpenAsync(ct))
        {
            await ExecAsync(connection, """
                INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
                VALUES ('Keeper', 0, 0, 0, 1)
                """, ct);
            await ExecAsync(connection,
                "INSERT INTO windows_meta (`key`, `value`) VALUES ('probe', 'keep-me') " +
                "ON CONFLICT(`key`) DO UPDATE SET `value` = excluded.`value`", ct);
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

        await using var reopened = await temp.Database.OpenAsync(ct);
        Assert.Equal(8L, await ScalarLongAsync(reopened, "PRAGMA user_version", ct));
        Assert.Equal(1L, await ScalarLongAsync(reopened, "SELECT COUNT(*) FROM profiles", ct));
        Assert.Equal("keep-me", await ScalarStringAsync(reopened,
            "SELECT value FROM windows_meta WHERE key='probe'", ct));
        Assert.Equal("58", await ScalarStringAsync(reopened,
            "SELECT value FROM windows_meta WHERE key='core_reference_version'", ct));
        Assert.Equal(V58IdentityHash, await ScalarStringAsync(reopened,
            "SELECT value FROM windows_meta WHERE key='core_reference_identity_hash'", ct));
        Assert.Equal("8", await ScalarStringAsync(reopened,
            "SELECT value FROM windows_meta WHERE key='windows_schema_version'", ct));
        Assert.Equal(0L, await ScalarLongAsync(reopened, "SELECT COUNT(*) FROM `local_file_progress`", ct));
        Assert.Equal("ok", await ScalarStringAsync(reopened, "PRAGMA integrity_check", ct));
    }

    [Fact]
    public async Task ProgressRowCascadesWithProfileAndMigrateIsIdempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();

        await using (var connection = await temp.Database.OpenAsync(ct))
        {
            var profileId = await ScalarLongAsync(connection, """
                INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
                VALUES ('Cascade', 0, 0, 0, 1); SELECT last_insert_rowid();
                """, ct);
            await ExecAsync(connection, """
                INSERT INTO local_file_progress (`profileId`, `path`, `sizeBytes`, `positionMs`, `durationMs`, `updatedAt`)
                VALUES (@profileId, '/tmp/movie.mkv', 1000, 500, 900, 12345)
                """, ct, ("@profileId", profileId));
            Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM `local_file_progress`", ct));

            await ExecAsync(connection, "DELETE FROM profiles WHERE id = @profileId", ct, ("@profileId", profileId));
            Assert.Equal(0L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM `local_file_progress`", ct));
        }

        await temp.Database.MigrateAsync(ct);
        await temp.Database.MigrateAsync(ct);

        await using var reopened = await temp.Database.OpenAsync(ct);
        Assert.Equal(8L, await ScalarLongAsync(reopened, "PRAGMA user_version", ct));
        Assert.Equal(1L, await ScalarLongAsync(reopened,
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='local_file_progress'", ct));
    }

    [Fact]
    public async Task PartialReplay_TableAlreadyExistsAtVersion7_MigratesCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();

        await using (var connection = await temp.Database.OpenAsync(ct))
        {
            var profileId = await ScalarLongAsync(connection, """
                INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
                VALUES ('Replay', 0, 0, 0, 1); SELECT last_insert_rowid();
                """, ct);
            await ExecAsync(connection, """
                INSERT INTO local_file_progress (`profileId`, `path`, `sizeBytes`, `positionMs`, `durationMs`, `updatedAt`)
                VALUES (@profileId, '/tmp/episode.mkv', 2000, 700, 1800, 999)
                """, ct, ("@profileId", profileId));
            await ExecAsync(connection, "PRAGMA user_version = 7", ct);
        }

        await temp.Database.MigrateAsync(ct);

        await using var reopened = await temp.Database.OpenAsync(ct);
        Assert.Equal(8L, await ScalarLongAsync(reopened, "PRAGMA user_version", ct));
        Assert.Equal(1L, await ScalarLongAsync(reopened, "SELECT COUNT(*) FROM `local_file_progress`", ct));
        Assert.Equal("58", await ScalarStringAsync(reopened,
            "SELECT value FROM windows_meta WHERE key='core_reference_version'", ct));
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

        await command.ExecuteNonQueryAsync(ct);
    }
}
