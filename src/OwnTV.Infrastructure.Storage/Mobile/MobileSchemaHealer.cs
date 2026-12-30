using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Minimal equivalent of the Core <c>healSchema</c>/<c>healSchemaIfDrifted</c> pair
/// (OwnTVDatabase, core-1.0.73): recreates missing external-content FTS tables (with a rebuild
/// from their content table) and missing non-unique indexes whose columns exist. The expected
/// objects are derived from the generated Room v57 baseline statements, so this list cannot
/// drift from the schema this build creates. Present-but-incompatible structures are never
/// dropped or replaced; unique indexes are never touched.
/// </summary>
internal static partial class MobileSchemaHealer
{
    private static readonly string[] FtsStatements = MobileSchema57.CreateStatements
        .Where(statement => statement.TrimStart().StartsWith("CREATE VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase))
        .ToArray();

    private static readonly string[] NonUniqueIndexStatements = MobileSchema57.CreateStatements
        .Where(statement => statement.TrimStart().StartsWith("CREATE INDEX", StringComparison.OrdinalIgnoreCase))
        .ToArray();

    internal static IReadOnlyList<string> FtsTableNames { get; } =
        FtsStatements.Select(statement => ExtractName(FtsNamePattern(), statement)).ToArray();

    internal static IReadOnlyList<string> NonUniqueIndexNames { get; } =
        NonUniqueIndexStatements.Select(statement => ExtractName(IndexNamePattern(), statement)).ToArray();

    internal static IReadOnlyList<string> ExpectedObjectNames { get; } =
        FtsTableNames.Concat(NonUniqueIndexNames).ToArray();

    /// <summary>Cheap single-query drift probe; heals only when something expected is missing.</summary>
    internal static async Task<bool> HealIfDriftedAsync(SqliteConnection connection, CancellationToken ct)
    {
        var present = await CountPresentObjectsAsync(connection, ct).ConfigureAwait(false);
        if (present >= ExpectedObjectNames.Count)
        {
            return false;
        }

        await HealAsync(connection, ct).ConfigureAwait(false);
        return true;
    }

    internal static async Task HealAsync(SqliteConnection connection, CancellationToken ct)
    {
        var existingNames = await ExistingObjectNamesAsync(connection, ct).ConfigureAwait(false);
        var existingTables = await ExistingTableNamesAsync(connection, ct).ConfigureAwait(false);

        foreach (var statement in FtsStatements)
        {
            var name = ExtractName(FtsNamePattern(), statement);
            if (existingNames.Contains(name))
            {
                continue;
            }

            var contentTable = ContentTablePattern().Match(statement);
            if (!contentTable.Success || !existingTables.Contains(contentTable.Groups[1].Value))
            {
                // Without its content table there is nothing safe to rebuild from.
                continue;
            }

            await ExecAsync(connection, statement, ct).ConfigureAwait(false);
            await ExecAsync(connection, $"INSERT INTO `{name}`(`{name}`) VALUES('rebuild')", ct).ConfigureAwait(false);
            existingNames.Add(name);
        }

        foreach (var statement in NonUniqueIndexStatements)
        {
            var name = ExtractName(IndexNamePattern(), statement);
            if (existingNames.Contains(name))
            {
                continue;
            }

            var target = IndexTargetPattern().Match(statement);
            if (!target.Success)
            {
                continue;
            }

            var table = target.Groups[1].Value;
            if (!existingTables.Contains(table))
            {
                continue;
            }

            var columns = target.Groups[2].Value.Split(',')
                .Select(column => column.Trim().Trim('`'))
                .Where(column => column.Length > 0)
                .ToArray();
            var existingColumns = await TableColumnsAsync(connection, table, ct).ConfigureAwait(false);
            if (columns.All(existingColumns.Contains))
            {
                await ExecAsync(connection, statement, ct).ConfigureAwait(false);
                existingNames.Add(name);
            }
        }
    }

    private static async Task<int> CountPresentObjectsAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        var placeholders = new string[ExpectedObjectNames.Count];
        for (var i = 0; i < ExpectedObjectNames.Count; i++)
        {
            var parameterName = $"@expected{i}";
            placeholders[i] = parameterName;
            command.Parameters.AddWithValue(parameterName, ExpectedObjectNames[i]);
        }

        command.CommandText =
            $"SELECT COUNT(*) FROM sqlite_master WHERE name IN ({string.Join(", ", placeholders)});";
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(ct).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<HashSet<string>> ExistingObjectNamesAsync(SqliteConnection connection, CancellationToken ct)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master;";
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static async Task<HashSet<string>> ExistingTableNamesAsync(SqliteConnection connection, CancellationToken ct)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table';";
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static async Task<HashSet<string>> TableColumnsAsync(
        SqliteConnection connection, string table, CancellationToken ct)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(`{table}`);";
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static async Task ExecAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string ExtractName(Regex pattern, string statement)
    {
        var match = pattern.Match(statement);
        return match.Success ? match.Groups[1].Value : string.Empty;
    }

    [GeneratedRegex("CREATE VIRTUAL TABLE (?:IF NOT EXISTS )?`([^`]+)`", RegexOptions.IgnoreCase)]
    private static partial Regex FtsNamePattern();

    [GeneratedRegex("CREATE INDEX (?:IF NOT EXISTS )?`([^`]+)`", RegexOptions.IgnoreCase)]
    private static partial Regex IndexNamePattern();

    [GeneratedRegex("content\\s*=\\s*`([^`]+)`", RegexOptions.IgnoreCase)]
    private static partial Regex ContentTablePattern();

    [GeneratedRegex("ON\\s+`([^`]+)`\\s*\\(([^)]*)\\)", RegexOptions.IgnoreCase)]
    private static partial Regex IndexTargetPattern();
}
