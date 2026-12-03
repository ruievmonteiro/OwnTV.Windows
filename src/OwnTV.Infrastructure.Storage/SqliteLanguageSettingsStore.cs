using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Persists the interface culture in the shared settings table.</summary>
public sealed class SqliteLanguageSettingsStore(StorageDatabase database) : ILanguageSettingsStore
{
    public const string DefaultCulture = "en-US";
    private const string Key = "app.language";

    private readonly StorageDatabase _database = database;

    public async Task<LanguageSettings> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", Key);

        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return new LanguageSettings(value as string is { Length: > 0 } culture ? culture : DefaultCulture);
    }

    public async Task SaveAsync(LanguageSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", Key);
        command.Parameters.AddWithValue("$value", settings.Culture);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
