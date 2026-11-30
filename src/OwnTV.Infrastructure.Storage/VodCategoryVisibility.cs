using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Applies the global category allowlist regex to VOD reads. VOD categories are plain names in
/// vod_titles (there is no categories row), so excluded names are resolved from distinct titles.
/// As with live TV, nothing is deleted: changing the regex is immediately reversible.
/// </summary>
internal static class VodCategoryVisibility
{
    internal static async Task<HashSet<string>> ExcludedNamesAsync(
        SqliteConnection connection,
        bool kidsOnly,
        CancellationToken ct)
    {
        var (pattern, showAll) = await CategoryVisibility
            .ReadPreferencesAsync(connection, ct).ConfigureAwait(false);
        var regex = showAll ? null : CategoryNameFilter.Compile(pattern);

        var excluded = new HashSet<string>(StringComparer.Ordinal);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT category_name FROM vod_titles;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            if (kidsOnly && AdultCategoryClassifier.IsAdult(name))
            {
                excluded.Add(name);
            }
            else if (regex is not null && !CategoryNameFilter.IsMatch(name, regex))
            {
                excluded.Add(name);
            }
        }

        return excluded;
    }

    /// <summary>Adds the exclusion predicate to a query and returns the SQL fragment.</summary>
    internal static string BuildClause(
        IReadOnlySet<string> excluded,
        List<(string Name, object Value)> bindings,
        string alias = "t")
    {
        if (excluded.Count == 0)
        {
            return string.Empty;
        }

        var names = excluded.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var parameters = names
            .Select((_, index) => "$vodExcluded" + index.ToString(CultureInfo.InvariantCulture))
            .ToArray();
        for (var index = 0; index < names.Length; index++)
        {
            bindings.Add((parameters[index], names[index]));
        }

        return alias + ".category_name NOT IN (" + string.Join(", ", parameters) + ")";
    }
}
