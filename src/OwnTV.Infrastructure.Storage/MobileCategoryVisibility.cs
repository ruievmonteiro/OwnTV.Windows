using System.Text;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase equivalent of legacy <c>CategoryVisibility</c>: resolves which LIVE category ids
/// are excluded by the global allowlist regex. Preferences live in <c>windows_meta</c> under the
/// same keys the legacy settings table used, so the Windows settings UI contract is unchanged; the
/// write side is <see cref="MobileSourceFilterStore" />. Nothing is deleted: changing the regex is
/// immediately reversible.
/// </summary>
internal static class MobileCategoryVisibility
{
    internal const string RegexKey = "sources.categoryRegex";
    internal const string ShowHiddenKey = "sources.showHiddenCategories";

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
        await using var command = connection.Command("SELECT id, name FROM categories WHERE mediaType = 'LIVE';");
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

        var column = tableAlias is null ? "categoryId" : tableAlias + ".categoryId";
        sql.Append("\n  AND ").Append(column).Append(" NOT IN (");
        var index = 0;
        foreach (var id in excluded.OrderBy(id => id))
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

        await using var command = connection.Command("""
            SELECT `key`, `value` FROM windows_meta WHERE `key` IN ($regex, $hidden);
            """).Bind("$regex", RegexKey).Bind("$hidden", ShowHiddenKey);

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
