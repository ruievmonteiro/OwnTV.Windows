using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Global source-filter preference stored in the shared settings table.</summary>
public sealed class SqliteSourceFilterStore(StorageDatabase database) : ISourceFilterStore
{
    private const string ShowHiddenKey = "sources.showHiddenCategories";

    private readonly StorageDatabase _database = database;

    public async Task<SourceFilterPreferences> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", ShowHiddenKey);

        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return new SourceFilterPreferences(
            bool.TryParse(value as string, out var show) && show);
    }

    public async Task SaveAsync(SourceFilterPreferences preferences, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", ShowHiddenKey);
        command.Parameters.AddWithValue("$value", preferences.ShowHiddenCategories.ToString());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
