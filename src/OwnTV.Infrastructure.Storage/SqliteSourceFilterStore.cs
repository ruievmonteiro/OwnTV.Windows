using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Global source-filter preferences stored in the shared settings table.</summary>
public sealed class SqliteSourceFilterStore(StorageDatabase database) : ISourceFilterStore
{
    private const string RegexKey = "sources.categoryRegex";
    private const string ShowHiddenKey = "sources.showHiddenCategories";

    private readonly StorageDatabase _database = database;

    public async Task<SourceFilterPreferences> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var values = await ReadValuesAsync(connection, ct).ConfigureAwait(false);
        return new SourceFilterPreferences(
            values.GetValueOrDefault(RegexKey) ?? string.Empty,
            bool.TryParse(values.GetValueOrDefault(ShowHiddenKey), out var show) && show);
    }

    public async Task SaveAsync(SourceFilterPreferences preferences, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await UpsertAsync(connection, RegexKey, preferences.CategoryRegex, ct).ConfigureAwait(false);
        await UpsertAsync(connection, ShowHiddenKey, preferences.ShowHiddenCategories.ToString(), ct)
            .ConfigureAwait(false);
    }

    private static async Task<Dictionary<string, string>> ReadValuesAsync(
        SqliteConnection connection,
        CancellationToken ct)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM settings WHERE key IN ($regex, $hidden);";
        command.Parameters.AddWithValue("$regex", RegexKey);
        command.Parameters.AddWithValue("$hidden", ShowHiddenKey);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            values[reader.GetString(0)] = reader.GetString(1);
        }

        return values;
    }

    private static async Task UpsertAsync(
        SqliteConnection connection,
        string key,
        string value,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
