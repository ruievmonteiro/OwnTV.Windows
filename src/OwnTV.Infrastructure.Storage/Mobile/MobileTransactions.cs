using System.Globalization;
using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// One write transaction on a single connection. DAO calls that receive the same connection take
/// part in it, mirroring Room's <c>useWriterConnection { immediateTransaction { … } }</c> contract.
/// </summary>
/// <remarks>
/// Implemented with named <c>SAVEPOINT</c>s rather than <c>BEGIN</c>: SQLite supports nesting, and a
/// DAO marked <c>@Transaction</c> called inside another transaction on the same connection becomes an
/// inner savepoint, released independently without committing the outer one (Room's SAVEPOINT
/// semantics). A top-level call starts a real transaction.
/// </remarks>
public static class MobileTransactions
{
    private static int _savepointCounter;

    public static async Task<T> RunAsync<T>(
        SqliteConnection connection,
        Func<SqliteConnection, CancellationToken, Task<T>> body,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(body);

        var name = NextSavepointName();
        await ExecuteRawAsync(connection, $"SAVEPOINT `{name}`", ct).ConfigureAwait(false);
        try
        {
            var result = await body(connection, ct).ConfigureAwait(false);
            await ExecuteRawAsync(connection, $"RELEASE `{name}`", ct).ConfigureAwait(false);
            return result;
        }
        catch
        {
            await RollbackSavepointAsync(connection, name).ConfigureAwait(false);
            throw;
        }
    }

    public static async Task RunAsync(
        SqliteConnection connection,
        Func<SqliteConnection, CancellationToken, Task> body,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(body);

        var name = NextSavepointName();
        await ExecuteRawAsync(connection, $"SAVEPOINT `{name}`", ct).ConfigureAwait(false);
        try
        {
            await body(connection, ct).ConfigureAwait(false);
            await ExecuteRawAsync(connection, $"RELEASE `{name}`", ct).ConfigureAwait(false);
        }
        catch
        {
            await RollbackSavepointAsync(connection, name).ConfigureAwait(false);
            throw;
        }
    }

    private static string NextSavepointName() =>
        "mobile_transaction_" + Interlocked.Increment(ref _savepointCounter).ToString(CultureInfo.InvariantCulture);

    private static async Task RollbackSavepointAsync(SqliteConnection connection, string name)
    {
        try
        {
            // ROLLBACK TO undoes what happened inside; RELEASE then pops the savepoint itself.
            await ExecuteRawAsync(connection, $"ROLLBACK TO `{name}`", CancellationToken.None).ConfigureAwait(false);
            await ExecuteRawAsync(connection, $"RELEASE `{name}`", CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Never mask the original failure with a cleanup failure.
        }
    }

    private static async Task ExecuteRawAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.Command(sql);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
