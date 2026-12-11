using System.Globalization;
using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Owns the Mobile-parity SQLite file: connection string, connection pragmas and versioned schema.
/// The schema and every table/column/constraint come from Room database version 57
/// (<see cref="MobileSchema57"/>); Windows-only additions live in <c>windows_meta</c> and future
/// migrations, and are listed in the parity documentation.
/// </summary>
public sealed class MobileDatabase
{
    /// <summary>
    /// Version of this Windows-owned database file. It is deliberately independent of the Room
    /// reference version (<see cref="RoomReferenceVersion"/>): the Windows file may gain
    /// platform-specific migrations while still targeting the same Mobile schema.
    /// </summary>
    public const int SchemaVersion = 1;

    /// <summary>Room schema version this layer is faithful to.</summary>
    public const int RoomReferenceVersion = MobileSchema57.ReferenceVersion;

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

    public async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);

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
            return;
        }

        await EnsureMetaAsync(connection, null, ct).ConfigureAwait(false);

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

        await EnsureMetaAsync(connection, transaction, ct).ConfigureAwait(false);

        await using (var identity = connection.CreateCommand())
        {
            identity.Transaction = transaction;
            identity.CommandText = $"PRAGMA application_id = {ApplicationId};";
            await identity.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var stamp = connection.CreateCommand())
        {
            stamp.Transaction = transaction;
            stamp.CommandText = $"PRAGMA user_version = {SchemaVersion};";
            await stamp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        transaction.Commit();
    }

    private static async Task EnsureMetaAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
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
            insert.Parameters.AddWithValue("$version", RoomReferenceVersion.ToString(CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$identity", MobileSchema57.ReferenceIdentityHash);
            insert.Parameters.AddWithValue("$schema", SchemaVersion.ToString(CultureInfo.InvariantCulture));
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
