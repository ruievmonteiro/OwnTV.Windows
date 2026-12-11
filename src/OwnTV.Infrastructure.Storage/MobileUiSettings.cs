using System.Globalization;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>MobileDatabase UI preferences (`ui.*` keys in `windows_meta`); legacy clamp/throw semantics preserved.</summary>
public sealed class MobileUiSettings(MobileDatabase database) : IUiSettingsStore
{
    private const string ScaleKey = "ui.scalePercent";
    private const string HideWithoutEpgKey = "ui.guideHideWithoutEpg";

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<UiPreferences> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT `key`, `value` FROM windows_meta WHERE `key` IN ($scale, $guide);
            """).Bind("$scale", ScaleKey).Bind("$guide", HideWithoutEpgKey);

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
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await using var command = conn.Command("""
                INSERT INTO windows_meta (`key`, `value`) VALUES ($scaleKey, $scaleValue)
                ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
                INSERT INTO windows_meta (`key`, `value`) VALUES ($guideKey, $guideValue)
                ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
                """).Bind("$scaleKey", ScaleKey)
                .Bind("$scaleValue", preferences.ScalePercent.ToString(CultureInfo.InvariantCulture))
                .Bind("$guideKey", HideWithoutEpgKey)
                .Bind("$guideValue", preferences.HideGuideChannelsWithoutEpg.ToString());
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }
}
