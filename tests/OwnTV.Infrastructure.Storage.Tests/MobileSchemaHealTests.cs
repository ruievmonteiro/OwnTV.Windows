using System.Text;
using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Schema-drift healing equivalent to Core's healSchema/healSchemaIfDrifted (1.0.73):
/// missing FTS tables and non-unique indexes are recreated; healthy schemas are a no-op;
/// unique indexes and present-but-incompatible structures are never touched. Temp DBs only.
/// </summary>
public sealed class MobileSchemaHealTests
{
    [Fact]
    public async Task HealthyDatabase_HealIsNoOp()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();

        var before = await SnapshotAsync(temp, ct);
        await temp.Database.MigrateAsync(ct);
        var after = await SnapshotAsync(temp, ct);

        Assert.Equal(before, after);
        await using var connection = await temp.Database.OpenAsync(ct);
        Assert.Equal(8L, await ScalarLongAsync(connection, "PRAGMA user_version", ct));
    }

    [Fact]
    public async Task MissingFtsTable_RecreatedWithDataPreserved()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();

        await using (var connection = await temp.Database.OpenAsync(ct))
        {
            await ExecAsync(connection, """
                INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
                VALUES ('Keeper', 0, 0, 0, 1)
                """, ct);
            await ExecAsync(connection, "DROP TABLE `movies_fts`", ct);
            Assert.Equal(0L, await ScalarLongAsync(connection,
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='movies_fts'", ct));
        }

        await temp.Database.MigrateAsync(ct);

        await using var reopened = await temp.Database.OpenAsync(ct);
        Assert.Equal(1L, await ScalarLongAsync(reopened,
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='movies_fts'", ct));
        Assert.Equal(1L, await ScalarLongAsync(reopened, "SELECT COUNT(*) FROM profiles", ct));
        Assert.Equal("ok", await ScalarStringAsync(reopened, "PRAGMA integrity_check", ct));
    }

    [Fact]
    public async Task MissingNonUniqueIndex_Recreated_UniqueIndexLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();

        await using (var connection = await temp.Database.OpenAsync(ct))
        {
            await ExecAsync(connection, "DROP INDEX `index_channels_sourceId_number`", ct);
            await ExecAsync(connection, "DROP INDEX `index_channels_sourceId_remoteId`", ct);
        }

        await temp.Database.MigrateAsync(ct);

        await using var reopened = await temp.Database.OpenAsync(ct);
        Assert.Equal(1L, await ScalarLongAsync(reopened,
            "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='index_channels_sourceId_number'", ct));
        // Unique indexes are deliberately outside the heal scope (Core parity): stay absent.
        Assert.Equal(0L, await ScalarLongAsync(reopened,
            "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='index_channels_sourceId_remoteId'", ct));

        // Second run: snapshot stable (idempotent).
        var before = await SnapshotAsync(temp, ct);
        await temp.Database.MigrateAsync(ct);
        Assert.Equal(before, await SnapshotAsync(temp, ct));
    }

    [Fact]
    public async Task MissingColumn_IndexCreationSkippedSafely()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = await TempMobileDatabase.CreateAsync();

        await using (var connection = await temp.Database.OpenAsync(ct))
        {
            await ExecAsync(connection, """
                INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
                VALUES ('Keeper', 0, 0, 0, 1)
                """, ct);

            var dependentIndexes = new List<string>();
            await using (var query = connection.CreateCommand())
            {
                query.CommandText =
                    "SELECT name FROM sqlite_master WHERE type='index' AND tbl_name='channels' " +
                    "AND sql LIKE '%`number`%';";
                await using var reader = await query.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    dependentIndexes.Add(reader.GetString(0));
                }
            }

            foreach (var index in dependentIndexes)
            {
                await ExecAsync(connection, $"DROP INDEX `{index}`", ct);
            }

            await ExecAsync(connection, "ALTER TABLE `channels` DROP COLUMN `number`", ct);
        }

        // Must complete without throwing: the index whose column is gone is skipped.
        await temp.Database.MigrateAsync(ct);

        await using var reopened = await temp.Database.OpenAsync(ct);
        Assert.Equal(8L, await ScalarLongAsync(reopened, "PRAGMA user_version", ct));
        Assert.Equal(1L, await ScalarLongAsync(reopened, "SELECT COUNT(*) FROM profiles", ct));
        Assert.Equal(0L, await ScalarLongAsync(reopened,
            "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='index_channels_sourceId_number'", ct));
        Assert.Equal("ok", await ScalarStringAsync(reopened, "PRAGMA integrity_check", ct));
        Assert.Equal(0L, await ScalarLongAsync(reopened, "SELECT COUNT(*) FROM pragma_foreign_key_check", ct));
    }

    private static async Task<string> SnapshotAsync(TempMobileDatabase temp, CancellationToken ct)
    {
        await using var connection = await temp.Database.OpenAsync(ct);
        var builder = new StringBuilder();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name, COALESCE(sql, '') FROM sqlite_master
            WHERE type='index' OR name LIKE '%\_fts' ESCAPE '\'
            ORDER BY name;
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            builder.Append(reader.GetString(0)).Append('|').Append(reader.GetString(1)).Append('\n');
        }

        return builder.ToString();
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

    private static async Task ExecAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }
}
