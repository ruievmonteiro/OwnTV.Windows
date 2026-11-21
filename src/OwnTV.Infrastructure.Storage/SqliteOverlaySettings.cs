using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Player overlay preferences stored in the shared key/value settings table.</summary>
public sealed class SqliteOverlaySettings(StorageDatabase database) : IOverlaySettingsStore
{
    private const string ClockEnabledKey = "overlay.clockEnabled";
    private const string ClockFontSizeKey = "overlay.clockFontSize";

    private readonly StorageDatabase _database = database;

    public async Task<OverlayPreferences> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM settings WHERE key LIKE 'overlay.%';";

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            values[reader.GetString(0)] = reader.GetString(1);
        }

        var clockEnabled = bool.TryParse(
            values.GetValueOrDefault(ClockEnabledKey),
            out var enabled)
            ? enabled
            : OverlayPreferences.Default.ClockEnabled;

        var fontSize = int.TryParse(
            values.GetValueOrDefault(ClockFontSizeKey),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var parsed)
            ? Math.Clamp(
                parsed,
                OverlayPreferences.MinClockFontSize,
                OverlayPreferences.MaxClockFontSize)
            : OverlayPreferences.Default.ClockFontSize;

        return new OverlayPreferences(clockEnabled, fontSize);
    }

    public async Task SaveAsync(OverlayPreferences preferences, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);

        if (preferences.ClockFontSize is < OverlayPreferences.MinClockFontSize or > OverlayPreferences.MaxClockFontSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(preferences),
                preferences.ClockFontSize,
                $"Clock font size must be between {OverlayPreferences.MinClockFontSize} and {OverlayPreferences.MaxClockFontSize} pixels.");
        }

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
                     (ClockEnabledKey, preferences.ClockEnabled.ToString(CultureInfo.InvariantCulture)),
                     (ClockFontSizeKey, preferences.ClockFontSize.ToString(CultureInfo.InvariantCulture))
                 })
        {
            key.Value = name;
            value.Value = text;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }
}
