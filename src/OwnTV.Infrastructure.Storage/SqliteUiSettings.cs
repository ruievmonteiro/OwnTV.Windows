using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Global shell preferences stored in the shared settings table.</summary>
public sealed class SqliteUiSettings(StorageDatabase database) : IUiSettingsStore
{
    private const string ScaleKey = "ui.scalePercent";
    private const string HideWithoutEpgKey = "ui.guideHideWithoutEpg";

    private readonly StorageDatabase _database = database;

    public async Task<UiPreferences> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM settings WHERE key IN ($scale, $guide);";
        command.Parameters.AddWithValue("$scale", ScaleKey);
        command.Parameters.AddWithValue("$guide", HideWithoutEpgKey);

        string? scaleText = null;
        string? hideText = null;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (reader.GetString(0) == ScaleKey)
            {
                scaleText = reader.GetString(1);
            }
            else
            {
                hideText = reader.GetString(1);
            }
        }

        var scale = int.TryParse(scaleText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, UiPreferences.MinScalePercent, UiPreferences.MaxScalePercent)
            : UiPreferences.Default.ScalePercent;
        var hide = bool.TryParse(hideText, out var flag)
            ? flag
            : UiPreferences.Default.HideGuideChannelsWithoutEpg;
        return new UiPreferences(scale, hide);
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
            INSERT INTO settings (key, value) VALUES ($scaleKey, $scaleValue)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            INSERT INTO settings (key, value) VALUES ($guideKey, $guideValue)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$scaleKey", ScaleKey);
        command.Parameters.AddWithValue(
            "$scaleValue",
            preferences.ScalePercent.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$guideKey", HideWithoutEpgKey);
        command.Parameters.AddWithValue("$guideValue", preferences.HideGuideChannelsWithoutEpg.ToString());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
