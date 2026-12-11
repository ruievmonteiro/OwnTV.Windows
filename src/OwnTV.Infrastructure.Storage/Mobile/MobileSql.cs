using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Small command helpers shared by the Mobile-parity DAOs. They keep the SQL in each DAO identical to
/// the query Room executes (snake_case is not used: Mobile columns are camelCase) and make
/// transactions explicit: a command always runs on the connection it was created from.
/// </summary>
public static class MobileSql
{
    public static SqliteCommand Command(this SqliteConnection connection, string sql)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }

    /// <summary>Binds a parameter, translating <c>null</c> to <see cref="DBNull"/>.</summary>
    public static SqliteCommand Bind(this SqliteCommand command, string name, object? value)
    {
        ArgumentNullException.ThrowIfNull(command);
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    /// <summary>
    /// SQL fragment for an <c>IN (…)</c> list. Mirrors Room: an empty list becomes <c>IN (NULL)</c>,
    /// which matches nothing.
    /// </summary>
    public static string InList(string prefix, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 0)
        {
            return "NULL";
        }

        var builder = new System.Text.StringBuilder();
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append('$').Append(prefix).Append(i);
        }

        return builder.ToString();
    }

    /// <summary>Binds a list for a fragment produced by <see cref="InList"/>.</summary>
    public static SqliteCommand BindList(this SqliteCommand command, string prefix, IReadOnlyList<long> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            command.Parameters.AddWithValue($"${prefix}{i}", values[i]);
        }

        return command;
    }

    /// <summary>Binds a list for a fragment produced by <see cref="InList"/>.</summary>
    public static SqliteCommand BindList(this SqliteCommand command, string prefix, IReadOnlyList<string> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            command.Parameters.AddWithValue($"${prefix}{i}", values[i]);
        }

        return command;
    }

    /// <summary>
    /// Runs an <c>INSERT</c> and returns the rowid Room would return: the new rowid, or -1 when the
    /// row was ignored by a conflict clause (Room's documented behaviour for ignored inserts).
    /// </summary>
    public static async Task<long> ExecuteInsertAsync(
        this SqliteCommand command,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await using var result = command.Connection!.Command("SELECT changes(), last_insert_rowid();");
        await using var reader = await result.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return -1;
        }

        return reader.GetInt64(0) == 0 ? -1 : reader.GetInt64(1);
    }

    /// <summary>Runs a statement that is expected to affect rows and returns the affected count.</summary>
    public static async Task<int> ExecuteCountAsync(this SqliteCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
