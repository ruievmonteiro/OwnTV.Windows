using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Resolves which category ids are excluded by the global allowlist regex. Kept in Storage
/// so catalog queries can drop non-matching rows before paging instead of filtering pages.
/// </summary>
internal static class CategoryVisibility
{
    private const string RegexKey = "sources.categoryRegex";
    private const string ShowHiddenKey = "sources.showHiddenCategories";

    internal static async Task<HashSet<long>> ExcludedIdsAsync(
        SqliteConnection connection,
        CancellationToken ct)
    {
        var (pattern, showAll) = await ReadPreferencesAsync(connection, ct).ConfigureAwait(false);
        if (showAll)
        {
            return [];
        }

        var regex = CategoryNameFilter.Compile(pattern);
        if (regex is null)
        {
            return [];
        }

        var excluded = new HashSet<long>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name FROM categories;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (!CategoryNameFilter.IsMatch(reader.GetString(1), regex))
            {
                excluded.Add(reader.GetInt64(0));
            }
        }

        return excluded;
    }

    internal static void AppendExclusion(
        StringBuilder sql,
        SqliteCommand command,
        HashSet<long> excluded,
        string? tableAlias = null)
    {
        if (excluded.Count == 0)
        {
            return;
        }

        var column = tableAlias is null ? "category_id" : tableAlias + ".category_id";
        sql.Append("\n  AND ").Append(column).Append(" NOT IN (");
        var index = 0;
        foreach (var id in excluded)
        {
            var name = "$excluded" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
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

    internal static async Task<(string? Pattern, bool ShowAll)> ReadPreferencesAsync(
        SqliteConnection connection,
        CancellationToken ct)
    {
        string? pattern = null;
        var showAll = false;

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM settings WHERE key IN ($regex, $hidden);";
        command.Parameters.AddWithValue("$regex", RegexKey);
        command.Parameters.AddWithValue("$hidden", ShowHiddenKey);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var value = reader.GetString(1);
            switch (reader.GetString(0))
            {
                case RegexKey:
                    pattern = value;
                    break;
                case ShowHiddenKey:
                    showAll = bool.TryParse(value, out var parsed) && parsed;
                    break;
            }
        }

        return (pattern, showAll);
    }
}
