using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Resolves which category ids are hidden by source regexes. Kept in Storage so the
/// catalog queries can exclude hidden rows before paging instead of filtering pages.
/// </summary>
internal static class CategoryVisibility
{
    private const string ShowHiddenKey = "sources.showHiddenCategories";

    internal static async Task<HashSet<long>> HiddenIdsAsync(
        SqliteConnection connection,
        CancellationToken ct)
    {
        if (await ShowHiddenAsync(connection, ct).ConfigureAwait(false))
        {
            return [];
        }

        var regexes = new Dictionary<long, Regex>();
        await using (var sources = connection.CreateCommand())
        {
            sources.CommandText = """
                SELECT id, category_regex FROM sources
                WHERE category_regex IS NOT NULL AND category_regex <> '';
                """;
            await using var sourceReader = await sources.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await sourceReader.ReadAsync(ct).ConfigureAwait(false))
            {
                var regex = CategoryNameFilter.Compile(sourceReader.GetString(1));
                if (regex is not null)
                {
                    regexes[sourceReader.GetInt64(0)] = regex;
                }
            }
        }

        if (regexes.Count == 0)
        {
            return [];
        }

        var hidden = new HashSet<long>();
        await using var categories = connection.CreateCommand();
        categories.CommandText = "SELECT id, source_id, name FROM categories;";
        await using var reader = await categories.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (regexes.TryGetValue(reader.GetInt64(1), out var regex) &&
                CategoryNameFilter.IsMatch(reader.GetString(2), regex))
            {
                hidden.Add(reader.GetInt64(0));
            }
        }

        return hidden;
    }

    internal static void AppendExclusion(
        StringBuilder sql,
        SqliteCommand command,
        HashSet<long> hidden,
        string? tableAlias = null)
    {
        if (hidden.Count == 0)
        {
            return;
        }

        var column = tableAlias is null ? "category_id" : tableAlias + ".category_id";
        sql.Append("\n  AND ").Append(column).Append(" NOT IN (");
        var index = 0;
        foreach (var id in hidden)
        {
            var name = "$hidden" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (index > 0)
            {
                sql.Append(", ");
            }

            sql.Append(name);
            command.Parameters.AddWithValue(name, id);
            index++;
        }

        sql.Append(')');
    }

    private static async Task<bool> ShowHiddenAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", ShowHiddenKey);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return bool.TryParse(value as string, out var show) && show;
    }
}
