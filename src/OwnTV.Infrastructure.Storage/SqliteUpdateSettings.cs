using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Update preferences stored in the shared key/value settings table.</summary>
public sealed class SqliteUpdateSettings(StorageDatabase database) : IUpdateSettingsStore
{
    private const string AutoCheckKey = "update.autoCheckEnabled";
    private const string LastCheckKey = "update.lastCheckUtcMs";
    private const string SkippedKey = "update.skippedVersion";

    private readonly StorageDatabase _database = database;

    public async Task<UpdateSettings> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM settings WHERE key LIKE 'update.%';";

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            values[reader.GetString(0)] = reader.GetString(1);
        }

        var autoCheck = !values.TryGetValue(AutoCheckKey, out var storedAuto) ||
                        !bool.TryParse(NormalizeBool(storedAuto), out var parsedAuto) || parsedAuto;
        var lastCheck = values.TryGetValue(LastCheckKey, out var storedLast) &&
                        long.TryParse(storedLast, out var parsedLast)
            ? parsedLast
            : 0;
        var skipped = values.GetValueOrDefault(SkippedKey);

        return new UpdateSettings(autoCheck, lastCheck, string.IsNullOrWhiteSpace(skipped) ? null : skipped);
    }

    public async Task SaveAsync(UpdateSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;

        var key = command.Parameters.Add("$key", SqliteType.Text);
        var value = command.Parameters.Add("$value", SqliteType.Text);
        foreach (var (name, text) in new[]
                 {
                     (AutoCheckKey, settings.AutoCheckEnabled ? "1" : "0"),
                     (LastCheckKey, settings.LastCheckUtcMs.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                     (SkippedKey, settings.SkippedVersion ?? string.Empty)
                 })
        {
            key.Value = name;
            value.Value = text;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static string NormalizeBool(string value) => value switch
    {
        "1" => bool.TrueString,
        "0" => bool.FalseString,
        _ => value
    };
}
