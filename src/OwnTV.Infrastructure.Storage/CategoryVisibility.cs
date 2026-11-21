using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Resolves which category ids are hidden by the global regex. Kept in Storage so the
/// catalog queries can exclude hidden rows before paging instead of filtering pages.
/// </summary>
internal static class CategoryVisibility
{
    private const string RegexKey = "sources.categoryRegex";
    private const string ShowHiddenKey = "sources.showHiddenCategories";

    internal static async Task<HashSet<long>> HiddenIdsAsync(
        SqliteConnection connection,
        CancellationToken ct)
    {
        var (pattern, showHidden) = await ReadPreferencesAsync(connection, ct).ConfigureAwait(false);
        if (showHidden)
        {
            return [];
        }

        var regex = CategoryNameFilter.Compile(pattern);
        if (regex is null)
        {
            return [];
        }

        var hidden = new HashSet<long>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name FROM categories;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (CategoryNameFilter.IsMatch(reader.GetString(1), regex))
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

    private static async Task<(string? Pattern, bool ShowHidden)> ReadPreferencesAsync(
        SqliteConnection connection,
        CancellationToken ct)
    {
        string? pattern = null;
        var showHidden = false;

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
                    showHidden = bool.TryParse(value, out var parsed) && parsed;
                    break;
            }
        }

        return (pattern, showHidden);
    }
}
