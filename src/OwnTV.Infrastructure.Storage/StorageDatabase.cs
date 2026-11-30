using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Owns the SQLite file: connection string, connection pragmas and schema migrations.
/// No ORM: repositories talk to <see cref="SqliteConnection"/> directly.
/// </summary>
public sealed class StorageDatabase
{
    private readonly string _connectionString;

    public StorageDatabase(string path)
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
            DefaultTimeout = 15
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

    /// <summary>Applies every pending migration inside a single transaction.</summary>
    public async Task MigrateAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);

        int current;
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = "PRAGMA user_version;";
            current = Convert.ToInt32(await read.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
        }

        var pending = Migrations.All.Where(m => m.Version > current).OrderBy(m => m.Version).ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        using var transaction = connection.BeginTransaction();
        foreach (var migration in pending)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = migration.Sql;

            try
            {
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch (SqliteException ex) when (IsAlreadyApplied(ex))
            {
                // A partially stamped database can replay a migration whose schema is already there.
                foreach (var statement in migration.Sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    await using var step = connection.CreateCommand();
                    step.Transaction = transaction;
                    step.CommandText = statement;
                    try
                    {
                        await step.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                    catch (SqliteException replay) when (IsAlreadyApplied(replay))
                    {
                    }
                }
            }
            catch (SqliteException ex)
            {
                throw new InvalidOperationException(
                    $"Migration {migration.Version} ({migration.Description}) failed.",
                    ex);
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

    private static bool IsAlreadyApplied(SqliteException ex) =>
        ex.SqliteErrorCode == 1 &&
        (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase) ||
         ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase));
}
