using System.Text.Json;
using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>Creates a migrated Mobile-parity SQLite file in the temp folder and deletes it afterwards.</summary>
internal sealed class TempMobileDatabase : IDisposable
{
    private TempMobileDatabase(string path)
    {
        Path = path;
        Database = new MobileDatabase(path);
    }

    internal string Path { get; }

    internal MobileDatabase Database { get; }

    internal static async Task<TempMobileDatabase> CreateAsync()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "owntv-tests");
        Directory.CreateDirectory(directory);

        var temp = new TempMobileDatabase(System.IO.Path.Combine(directory, $"{Guid.NewGuid():N}-core.db"));
        await temp.Database.MigrateAsync();
        return temp;
    }

    public void Dispose()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            SqliteConnection.ClearAllPools();

            try
            {
                foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
                {
                    var file = Path + suffix;
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                }

                return;
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }

        // A leftover temp file must never fail a test run.
    }
}

/// <summary>
/// Verifies that the Windows Mobile-parity database reproduces the Room schema exported by OwnTV_Core
/// (docs/architecture/mobile-db-parity/reference/room-57.json), not merely a similar schema.
/// </summary>
public sealed class MobileDatabaseSchemaTests
{
    private static readonly JsonElement Database = LoadReference();

    [Fact]
    public async Task FreshFile_CreatesEveryRoomEntity()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        var tables = await ReadNamesAsync(connection, "table");
        foreach (var entity in Entities())
        {
            Assert.Contains(entity.GetProperty("tableName").GetString()!, tables);
        }

        Assert.Contains("windows_meta", tables);
    }

    [Fact]
    public async Task FreshFile_StoresCreateStatementsVerbatim()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        foreach (var entity in Entities())
        {
            var table = entity.GetProperty("tableName").GetString()!;
            var expected = entity.GetProperty("createSql").GetString()!.Replace("${TABLE_NAME}", table, StringComparison.Ordinal);
            var actual = await ReadSqlAsync(connection, "table", table);

            Assert.NotNull(actual);
            Assert.Equal(Normalize(expected), Normalize(actual));
        }
    }

    [Fact]
    public async Task FreshFile_StoresEveryIndex()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        var indexNames = await ReadNamesAsync(connection, "index");
        foreach (var entity in Entities())
        {
            var table = entity.GetProperty("tableName").GetString()!;
            if (!entity.TryGetProperty("indices", out var indices))
            {
                continue;
            }

            foreach (var index in indices.EnumerateArray())
            {
                var name = index.GetProperty("name").GetString()!;
                var expected = index.GetProperty("createSql").GetString()!.Replace("${TABLE_NAME}", table, StringComparison.Ordinal);
                var actual = await ReadSqlAsync(connection, "index", name);

                Assert.Contains(name, indexNames);
                Assert.NotNull(actual);
                Assert.Equal(Normalize(expected), Normalize(actual));
            }
        }
    }

    [Fact]
    public async Task FreshFile_StoresEveryFtsContentSyncTrigger()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        var triggerNames = await ReadNamesAsync(connection, "trigger");
        foreach (var entity in Entities())
        {
            if (!entity.TryGetProperty("contentSyncTriggers", out var triggers))
            {
                continue;
            }

            foreach (var trigger in triggers.EnumerateArray())
            {
                var name = TriggerName(trigger.GetString()!);
                var actual = await ReadSqlAsync(connection, "trigger", name);

                Assert.Contains(name, triggerNames);
                Assert.NotNull(actual);
                Assert.Equal(Normalize(trigger.GetString()!), Normalize(actual));
            }
        }
    }

    [Fact]
    public async Task FreshFile_ColumnsMatchRoomFields()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        foreach (var entity in Entities())
        {
            if (entity.TryGetProperty("ftsVersion", out _))
            {
                continue; // FTS4 virtual tables expose no declared column type in PRAGMA table_info.
            }

            var table = entity.GetProperty("tableName").GetString()!;
            var expected = entity.GetProperty("fields").EnumerateArray()
                .Select(field => (
                    Name: field.GetProperty("columnName").GetString()!,
                    Type: field.GetProperty("affinity").GetString()!,
                    NotNull: field.TryGetProperty("notNull", out var flag) && flag.GetBoolean()))
                .ToArray();

            var actual = new List<(string Name, string Type, bool NotNull)>();
            await using (var command = connection.Command($"PRAGMA table_info(`{table}`)"))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    actual.Add((reader.GetString(1), reader.GetString(2), reader.GetInt64(3) != 0));
                }
            }

            Assert.Equal(expected.Length, actual.Count);
            for (var i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i].Name, actual[i].Name);
                Assert.Equal(expected[i].Type, actual[i].Type);
                Assert.Equal(expected[i].NotNull, actual[i].NotNull);
            }
        }
    }

    [Fact]
    public async Task FreshFile_ReportsExpectedPragmas()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        Assert.Equal(MobileDatabase.SchemaVersion, await ScalarAsync<long>(connection, "PRAGMA user_version"));
        Assert.Equal(MobileDatabase.ApplicationId, await ScalarAsync<long>(connection, "PRAGMA application_id"));
        Assert.Equal(1L, await ScalarAsync<long>(connection, "PRAGMA foreign_keys"));
        Assert.Equal("wal", (await ScalarAsync<string>(connection, "PRAGMA journal_mode"))!.ToLowerInvariant());
    }

    [Fact]
    public async Task Migrate_AppliesWave2CatalogExtensionsToAVersion1File()
    {
        using var temp = await TempMobileDatabase.CreateAsync();

        await using (var connection = await temp.Database.OpenAsync())
        {
            foreach (var table in new[]
                     {
                         "windows_episode_extensions",
                         "windows_series_extensions",
                         "windows_movie_extensions",
                         "windows_channel_extensions",
                         "windows_source_epg_extensions",
                         "windows_source_extensions",
                     })
            {
                await using var drop = connection.Command($"DROP TABLE `{table}`");
                await drop.ExecuteNonQueryAsync();
            }

            await using var insert = connection.Command("""
                INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
                VALUES ('Default', 0, 0, 0, 1)
                """);
            await insert.ExecuteNonQueryAsync();

            await using var version = connection.Command("PRAGMA user_version = 1;");
            await version.ExecuteNonQueryAsync();
        }

        await temp.Database.MigrateAsync();

        await using var reopened = await temp.Database.OpenAsync();
        Assert.Equal(MobileDatabase.SchemaVersion, await ScalarAsync<long>(reopened, "PRAGMA user_version"));
        Assert.Equal(1L, await ScalarAsync<long>(reopened, "SELECT COUNT(*) FROM profiles"));
        foreach (var table in new[]
                 {
                     "windows_source_extensions",
                     "windows_source_epg_extensions",
                     "windows_channel_extensions",
                     "windows_movie_extensions",
                     "windows_series_extensions",
                     "windows_episode_extensions",
                 })
        {
            Assert.Equal(0L, await ScalarAsync<long>(reopened, $"SELECT COUNT(*) FROM `{table}`"));
        }
    }

    [Fact]
    public async Task Migrate_IsIdempotentAndNeverRecreatesTheFile()
    {
        using var temp = await TempMobileDatabase.CreateAsync();

        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var command = connection.Command("""
                INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
                VALUES ('Default', 0, 0, 0, 1)
                """);
            await command.ExecuteNonQueryAsync();
        }

        await temp.Database.MigrateAsync();

        await using var reopened = await temp.Database.OpenAsync();
        Assert.Equal(1L, await ScalarAsync<long>(reopened, "SELECT COUNT(*) FROM profiles"));
    }

    [Fact]
    public async Task Migrate_RefusesAFileWrittenByANewerBuild()
    {
        using var temp = await TempMobileDatabase.CreateAsync();

        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var command = connection.Command($"PRAGMA user_version = {MobileDatabase.SchemaVersion + 1};");
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => temp.Database.MigrateAsync());
    }

    [Fact]
    public async Task ForeignKeys_AreEnforcedAndCascade()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        await using (var orphan = connection.Command("""
            INSERT INTO channels (`sourceId`, `name`, `streamUrl`, `sortOrder`, `catchup`, `catchupDays`, `contentHash`, `catchupCorrectionMin`, `nameKey`)
            VALUES (999, 'Orphan', 'http://example.test/live', 0, 0, 0, 0, 0, 'orphan')
            """))
        {
            await Assert.ThrowsAsync<SqliteException>(() => orphan.ExecuteNonQueryAsync());
        }

        await using (var source = connection.Command("""
            INSERT INTO sources (`name`, `type`, `url`, `syncLive`, `syncMovies`, `syncSeries`, `hlsSupported`, `preferHls`,
                `livePrerollSecs`, `liveLatencyCustomSecs`, `maxConnections`, `maxConnectionsProbedAt`, `createdAt`)
            VALUES ('Playlist', 'M3U', 'http://example.test/list.m3u', 1, 1, 1, 0, 0, -1, -1, 0, 0, 1)
            RETURNING id
            """))
        {
            var sourceId = (long)(await source.ExecuteScalarAsync())!;
            await using var channel = connection.Command($"""
                INSERT INTO channels (`sourceId`, `name`, `streamUrl`, `sortOrder`, `catchup`, `catchupDays`, `contentHash`, `catchupCorrectionMin`, `nameKey`)
                VALUES ({sourceId}, 'News', 'http://example.test/live', 0, 0, 0, 0, 0, 'news')
                """);
            await channel.ExecuteNonQueryAsync();
        }

        await using (var delete = connection.Command("DELETE FROM sources"))
        {
            await delete.ExecuteNonQueryAsync();
        }

        Assert.Equal(0L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM channels"));
    }

    [Fact]
    public async Task Fts_UnicodeTokenizedTablesFollowContentChanges()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        await EnsureSourceAsync(connection);

        await using (var insert = connection.Command("""
            INSERT INTO channels (`sourceId`, `name`, `streamUrl`, `sortOrder`, `catchup`, `catchupDays`, `contentHash`, `catchupCorrectionMin`, `nameKey`)
            VALUES (1, 'Ação Notícias', 'http://example.test/live', 0, 0, 0, 0, 0, 'ação notícias')
            """))
        {
            await insert.ExecuteNonQueryAsync();
        }

        Assert.Equal(1L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'acao'"));

        await using (var update = connection.Command("UPDATE channels SET name = 'Rádio Clube' WHERE id = 1"))
        {
            await update.ExecuteNonQueryAsync();
        }

        Assert.Equal(0L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'acao'"));
        Assert.Equal(1L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'radio'"));

        await using (var delete = connection.Command("DELETE FROM channels WHERE id = 1"))
        {
            await delete.ExecuteNonQueryAsync();
        }

        Assert.Equal(0L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'radio'"));
    }

    [Fact]
    public async Task Fts_EpisodesKeepTheRoomDefaultTokenizer()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();
        await EnsureSourceAsync(connection);

        await using (var series = connection.Command("""
            INSERT INTO series (`id`, `sourceId`, `name`, `sortOrder`, `contentHash`, `episodesSyncedAt`,
                `canonicalTitle`, `titleSignature`, `qualityRank`, `nameKey`)
            VALUES (1, 1, 'Show', 0, 0, 0, '', '', 0, 'show')
            """))
        {
            await series.ExecuteNonQueryAsync();
        }

        await using (var insert = connection.Command("""
            INSERT INTO episodes (`seriesId`, `seasonNumber`, `episodeNumber`, `name`, `streamUrl`)
            VALUES (1, 1, 1, 'Ação', 'http://example.test/episode')
            """))
        {
            await insert.ExecuteNonQueryAsync();
        }

        Assert.Equal(1L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM episodes_fts WHERE episodes_fts MATCH 'Ação'"));
        Assert.Equal(0L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM episodes_fts WHERE episodes_fts MATCH 'acao'"));
    }

    [Fact]
    public async Task WindowsMeta_RecordsTheReferenceVersionAndIdentity()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        await using var command = connection.Command("SELECT `key`, `value` FROM windows_meta");
        await using var reader = await command.ExecuteReaderAsync();
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            meta[reader.GetString(0)] = reader.GetString(1);
        }

        Assert.Equal("mobile-parity", meta["db_role"]);
        Assert.Equal("57", meta["core_reference_version"]);
        Assert.Equal("da12474fdb9815f56bde8a16207cb262", meta["core_reference_identity_hash"]);
        Assert.Equal(MobileDatabase.SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), meta["windows_schema_version"]);
    }

    private static JsonElement LoadReference()
    {
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Reference", "room-57.json");
        Assert.True(File.Exists(path), $"Reference schema not found at {path}.");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("database").Clone();
    }

    private static async Task EnsureSourceAsync(SqliteConnection connection)
    {
        await using var command = connection.Command("""
            INSERT INTO sources (`id`, `name`, `type`, `url`, `syncLive`, `syncMovies`, `syncSeries`,
                `hlsSupported`, `preferHls`, `livePrerollSecs`, `liveLatencyCustomSecs`, `maxConnections`,
                `maxConnectionsProbedAt`, `createdAt`)
            VALUES (1, 'Playlist', 'M3U', 'http://example.test/list.m3u', 1, 1, 1, 0, 0, -1, -1, 0, 0, 1)
            """);
        await command.ExecuteNonQueryAsync();
    }

    private static IEnumerable<JsonElement> Entities() =>
        Database.GetProperty("entities").EnumerateArray();

    private static async Task<List<string>> ReadNamesAsync(SqliteConnection connection, string type)
    {
        await using var command = connection.Command("SELECT name FROM sqlite_master WHERE type = $type").Bind("$type", type);
        await using var reader = await command.ExecuteReaderAsync();
        var names = new List<string>();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static async Task<string?> ReadSqlAsync(SqliteConnection connection, string type, string name)
    {
        await using var command = connection
            .Command("SELECT sql FROM sqlite_master WHERE type = $type AND name = $name")
            .Bind("$type", type)
            .Bind("$name", name);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : (string)value;
    }

    private static async Task<T> ScalarAsync<T>(SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        var value = await command.ExecuteScalarAsync();
        Assert.NotNull(value);
        return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string TriggerName(string sql)
    {
        const string marker = "CREATE TRIGGER IF NOT EXISTS ";
        var start = sql.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = sql.IndexOf(' ', start);
        return sql[start..end];
    }

    private static string Normalize(string sql) =>
        string.Join(' ', sql.Replace("IF NOT EXISTS ", string.Empty, StringComparison.Ordinal)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
