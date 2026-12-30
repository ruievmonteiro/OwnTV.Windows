using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Owns the Mobile-parity SQLite file: connection string, connection pragmas and versioned schema.
/// The baseline schema comes from Room database version 57 (<see cref="MobileSchema57"/>);
/// migration v8 aligns the reference to Room v58 (Core 1.0.73). Windows-only additions live in
/// <c>windows_meta</c> and future migrations, and are listed in the parity documentation.
/// </summary>
public sealed class MobileDatabase
{
    /// <summary>
    /// Version of this Windows-owned database file. It is deliberately independent of the Room
    /// reference version (<see cref="RoomReferenceVersion"/>): the Windows file may gain
    /// platform-specific migrations while still targeting the same Mobile schema.
    /// </summary>
    public const int SchemaVersion = 8;

    /// <summary>Room v57 baseline version; later versions are Windows-only migrations.</summary>
    public const int RoomBaselineVersion = 1;

    /// <summary>Room schema version this layer is faithful to (Core 1.0.73).</summary>
    public const int RoomReferenceVersion = 58;

    /// <summary>Room identity hash of schema v58 (Core 1.0.73, <c>58.json</c>).</summary>
    public const string RoomReferenceIdentityHash = "d58236ae6447eccb84108a174d452697";

    /// <summary>SQLite application id ("OTVM") marking the file as the Mobile-parity database.</summary>
    public const int ApplicationId = 0x4F54564D;

    private const string MetaTableSql = """
        CREATE TABLE IF NOT EXISTS `windows_meta` (
            `key` TEXT NOT NULL PRIMARY KEY,
            `value` TEXT NOT NULL
        ) WITHOUT ROWID;
        """;

    private readonly string _connectionString;

    public MobileDatabase(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        Path = System.IO.Path.GetFullPath(path);
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 15,
        }.ToString();
    }

    public string Path { get; }

    /// <summary>
    /// Table-invalidation stream, matching Room's invalidation tracker. Fired with the changed table
    /// name when a transaction commits, and with <c>*</c> when a transaction rolls back. Flows created
    /// with <see cref="Observe{T}"/> consume it; no polling. Changes inside a transaction are only
    /// reported once it commits.
    /// </summary>
    public event Action<string>? TableChanged;

    /// <summary>
    /// Wraps any snapshot DAO query in a re-emitting observable (Room <c>Flow</c> equivalent): emits
    /// the current value, then re-queries whenever a transaction touching <paramref name="tables"/>
    /// commits (all tables when none are named). Source for streaming consumers; one-shot reads can
    /// keep calling the DAO directly.
    /// </summary>
    public MobileFlow<T> Observe<T>(
        Func<SqliteConnection, CancellationToken, Task<T>> query,
        params string[] tables) =>
        new(this, query, tables);

    public async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            RegisterChangeHooks(connection);

            await using var pragmas = connection.CreateCommand();
            pragmas.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA foreign_keys = ON;
                PRAGMA busy_timeout = 5000;
                PRAGMA temp_store = MEMORY;
                """;
            await pragmas.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// SQLite's update hook omits WITHOUT ROWID tables; lightweight triggers report those table
    /// invalidations into the same per-connection set. Discovered rather than hard-coded so future
    /// Windows-only WITHOUT ROWID tables are covered too.
    /// </summary>
    private static async Task EnsureWithoutRowidInvalidationTriggersAsync(SqliteConnection connection, CancellationToken ct)
    {
        var withoutRowidTables = new List<string>();
        await using (var read = connection.Command("""
            SELECT name, sql FROM sqlite_master
            WHERE type = 'table' AND sql IS NOT NULL
            """))
        await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var name = reader.GetString(0);
                var sql = reader.GetString(1);
                if (name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (sql.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase))
                {
                    withoutRowidTables.Add(name);
                }
            }
        }

        foreach (var table in withoutRowidTables)
        {
            var quotedTable = QuoteIdentifier(table);
            var tableLiteral = table.Replace("'", "''", StringComparison.Ordinal);
            var notify = $"SELECT mobile_invalidation_notify('{tableLiteral}');";

            foreach (var (suffix, timing) in new[]
                     {
                         ("AFTER_INSERT", "AFTER INSERT"),
                         ("AFTER_UPDATE", "AFTER UPDATE"),
                         ("AFTER_DELETE", "AFTER DELETE"),
                     })
            {
                var triggerName = QuoteIdentifier($"mobile_invalidation_{table}_{suffix}");
                var sql =
                    $"CREATE TRIGGER IF NOT EXISTS {triggerName} {timing} ON {quotedTable} BEGIN {notify} END";
                await using var create = connection.Command(sql);
                await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private static string QuoteIdentifier(string identifier) =>
        "`" + identifier.Replace("`", "``", StringComparison.Ordinal) + "`";

    /// <summary>Roots native WAL-hook delegates for exactly as long as their connection lives.</summary>
    private static readonly ConditionalWeakTable<SqliteConnection, NativeSqlite.WalHook> WalHooks = new();

    private void RegisterChangeHooks(SqliteConnection connection)
    {
        // SQLite's update/WAL/rollback hooks are SQLitePCL raw extras Microsoft.Data.Sqlite does
        // not wrap. Per connection, changes accumulate until the outermost transaction commits.
        var pending = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var handle = connection.Handle ?? throw new InvalidOperationException("SQLite connection handle is not open.");
        var nativeHandle = handle.DangerousGetHandle();

        // SQLite's native update hook does not report changes to WITHOUT ROWID tables. Trigger
        // fallbacks call this function instead; ConcurrentDictionary coalesces duplicate reports on
        // tables covered by both mechanisms.
        connection.CreateFunction(
            "mobile_invalidation_notify",
            (string? tableName) =>
            {
                if (!string.IsNullOrEmpty(tableName))
                {
                    pending[tableName] = 0;
                }

                return 0;
            });

        SQLitePCL.raw.sqlite3_update_hook(
            handle,
            (userData, updateType, database, table, rowid) =>
            {
                if (!string.IsNullOrEmpty(table))
                {
                    pending[table] = 0;
                }
            },
            null);

        var walHook = new NativeSqlite.WalHook(
            (userData, database, databaseName, pageCount) =>
            {
                if (pending.IsEmpty)
                {
                    return 0;
                }

                var changed = pending.Keys.ToArray();
                pending.Clear();
                foreach (var table in changed)
                {
                    RaiseTableChanged(table);
                }

                return 0;
            });
        WalHooks.Add(connection, walHook);
        NativeSqlite.sqlite3_wal_hook(nativeHandle, walHook, IntPtr.Zero);

        SQLitePCL.raw.sqlite3_rollback_hook(
            handle,
            userData =>
            {
                pending.Clear();
                RaiseTableChanged("*");
            },
            null);

        void DetachChangeHooks(object? sender, StateChangeEventArgs e)
        {
            if (e.CurrentState != ConnectionState.Closed)
            {
                return;
            }

            try
            {
                SQLitePCL.raw.sqlite3_update_hook(handle, (SQLitePCL.delegate_update?)null, null);
                SQLitePCL.raw.sqlite3_rollback_hook(handle, (SQLitePCL.delegate_rollback?)null, null);
                NativeSqlite.sqlite3_wal_hook(nativeHandle, hook: null, IntPtr.Zero);
            }
            catch
            {
                // Connection teardown must never throw from hook cleanup; native state is discarded.
            }

            WalHooks.Remove(connection);
            connection.StateChange -= DetachChangeHooks;
        }

        connection.StateChange += DetachChangeHooks;
    }

    private void RaiseTableChanged(string table) => TableChanged?.Invoke(table);

    /// <summary>
    /// Creates the schema on a fresh file and applies pending Windows migrations. It never drops or
    /// recreates an existing database, and refuses to open a file written by a newer build.
    /// </summary>
    public async Task MigrateAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);

        int current;
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = "PRAGMA user_version;";
            current = Convert.ToInt32(
                await read.ExecuteScalarAsync(ct).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
        }

        if (current > SchemaVersion)
        {
            throw new InvalidOperationException(
                $"Core database '{Path}' has schema version {current}, but this build only supports {SchemaVersion}.");
        }

        if (current == 0)
        {
            await CreateFreshAsync(connection, ct).ConfigureAwait(false);
            await EnsureWithoutRowidInvalidationTriggersAsync(connection, ct).ConfigureAwait(false);
            await ApplyPendingMigrationsAsync(connection, RoomBaselineVersion, ct).ConfigureAwait(false);
            await MobileSchemaHealer.HealIfDriftedAsync(connection, ct).ConfigureAwait(false);
            await StampCurrentReferenceMetaAsync(connection, ct).ConfigureAwait(false);
            return;
        }

        await EnsureMetaAsync(
            connection, null, MobileSchema57.ReferenceVersion, MobileSchema57.ReferenceIdentityHash, current, ct)
            .ConfigureAwait(false);
        await EnsureWithoutRowidInvalidationTriggersAsync(connection, ct).ConfigureAwait(false);
        await ApplyPendingMigrationsAsync(connection, current, ct).ConfigureAwait(false);
        await MobileSchemaHealer.HealIfDriftedAsync(connection, ct).ConfigureAwait(false);
        await StampCurrentReferenceMetaAsync(connection, ct).ConfigureAwait(false);
    }

    /// <summary>Stamps the current Room reference (v58) only after migrations have completed.</summary>
    private static Task StampCurrentReferenceMetaAsync(SqliteConnection connection, CancellationToken ct) =>
        EnsureMetaAsync(connection, null, RoomReferenceVersion, RoomReferenceIdentityHash, SchemaVersion, ct);

    private static async Task ApplyPendingMigrationsAsync(
        SqliteConnection connection,
        int current,
        CancellationToken ct)
    {
        var pending = MobileMigrations.All
            .Where(m => m.Version > current)
            .OrderBy(m => m.Version)
            .ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        using var transaction = connection.BeginTransaction();
        foreach (var migration in pending)
        {
            foreach (var statement in migration.Statements)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = statement;
                try
                {
                    await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                catch (SqliteException ex) when (IsAlreadyApplied(ex))
                {
                    // A partially stamped file can replay a migration whose objects already exist.
                }
            }
        }

        await using (var stamp = connection.CreateCommand())
        {
            stamp.Transaction = transaction;
            stamp.CommandText = $"PRAGMA user_version = {pending[^1].Version};";
            await stamp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        transaction.Commit();
    }

    private async Task CreateFreshAsync(SqliteConnection connection, CancellationToken ct)
    {
        using var transaction = connection.BeginTransaction();

        foreach (var statement in MobileSchema57.CreateStatements)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var meta = connection.CreateCommand())
        {
            meta.Transaction = transaction;
            meta.CommandText = MetaTableSql;
            await meta.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await EnsureMetaAsync(
            connection, transaction,
            MobileSchema57.ReferenceVersion, MobileSchema57.ReferenceIdentityHash, RoomBaselineVersion, ct)
            .ConfigureAwait(false);

        await using (var identity = connection.CreateCommand())
        {
            identity.Transaction = transaction;
            identity.CommandText = $"PRAGMA application_id = {ApplicationId};";
            await identity.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var stamp = connection.CreateCommand())
        {
            stamp.Transaction = transaction;
            stamp.CommandText = $"PRAGMA user_version = {RoomBaselineVersion};";
            await stamp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        transaction.Commit();
    }

    private static async Task EnsureMetaAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        int referenceVersion,
        string referenceIdentityHash,
        int windowsSchemaVersion,
        CancellationToken ct)
    {
        await using (var create = connection.CreateCommand())
        {
            create.Transaction = transaction;
            create.CommandText = MetaTableSql;
            await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT OR REPLACE INTO `windows_meta` (`key`, `value`) VALUES
                    ('db_role', 'mobile-parity'),
                    ('core_reference_version', $version),
                    ('core_reference_identity_hash', $identity),
                    ('windows_schema_version', $schema);
                """;
            insert.Parameters.AddWithValue("$version", referenceVersion.ToString(CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$identity", referenceIdentityHash);
            insert.Parameters.AddWithValue("$schema", windowsSchemaVersion.ToString(CultureInfo.InvariantCulture));
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static bool IsAlreadyApplied(SqliteException ex) =>
        ex.SqliteErrorCode == 1 &&
        (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase) ||
         ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase));
}

/// <summary>One Windows migration of the Mobile-parity database.</summary>
public sealed record MobileMigration(int Version, string Description, IReadOnlyList<string> Statements);


internal static class NativeSqlite
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int WalHook(
        IntPtr userData,
        IntPtr database,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? databaseName,
        int pageCount);

    [DllImport("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr sqlite3_wal_hook(IntPtr database, WalHook? hook, IntPtr userData);
}