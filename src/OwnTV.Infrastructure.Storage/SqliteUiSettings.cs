using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Global shell preferences stored in the shared settings table.</summary>
public sealed class SqliteUiSettings(StorageDatabase database) : IUiSettingsStore
{
    private const string ScaleKey = "ui.scalePercent";

    private readonly StorageDatabase _database = database;

    public async Task<UiPreferences> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", ScaleKey);

        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var scale = int.TryParse(value as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, UiPreferences.MinScalePercent, UiPreferences.MaxScalePercent)
            : UiPreferences.Default.ScalePercent;
        return new UiPreferences(scale);
    }

    public async Task SaveAsync(UiPreferences preferences, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        if (preferences.ScalePercent is < UiPreferences.MinScalePercent or > UiPreferences.MaxScalePercent)
        {
            throw new ArgumentOutOfRangeException(
                nameof(preferences),
                preferences.ScalePercent,
                $"UI scale must be between {UiPreferences.MinScalePercent} and {UiPreferences.MaxScalePercent} percent.");
        }

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", ScaleKey);
        command.Parameters.AddWithValue(
            "$value",
            preferences.ScalePercent.ToString(CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
