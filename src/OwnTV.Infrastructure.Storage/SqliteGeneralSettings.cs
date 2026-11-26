using System.Text.Json;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>User-changed values from the settings catalog, stored as one JSON document.</summary>
public sealed class SqliteGeneralSettings(StorageDatabase database) : IGeneralSettingsStore
{
    private const string ValuesKey = "general.values";

    private readonly StorageDatabase _database = database;

    public async Task<GeneralSettings> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", ValuesKey);

        var text = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(text))
        {
            return new GeneralSettings();
        }

        var values = JsonSerializer.Deserialize<Dictionary<string, string>>(text);
        return values is null ? new GeneralSettings() : new GeneralSettings(values);
    }

    public async Task SaveAsync(GeneralSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", ValuesKey);
        command.Parameters.AddWithValue(
            "$value",
            JsonSerializer.Serialize(settings.Overrides, new JsonSerializerOptions { WriteIndented = false }));

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
