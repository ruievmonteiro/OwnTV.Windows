using System.Globalization;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>MobileDatabase overlay preferences (`overlay.*` keys in `windows_meta`); legacy semantics preserved.</summary>
public sealed class MobileOverlaySettings(MobileDatabase database) : IOverlaySettingsStore
{
    private const string ClockEnabledKey = "overlay.clockEnabled";
    private const string ClockFontSizeKey = "overlay.clockFontSize";

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<OverlayPreferences> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT `key`, `value` FROM windows_meta WHERE `key` LIKE 'overlay.%';
            """);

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
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            foreach (var (name, text) in new[]
                     {
                         (ClockEnabledKey, preferences.ClockEnabled.ToString(CultureInfo.InvariantCulture)),
                         (ClockFontSizeKey, preferences.ClockFontSize.ToString(CultureInfo.InvariantCulture)),
                     })
            {
                await using var command = conn.Command("""
                    INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
                    ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
                    """).Bind("$key", name).Bind("$value", text);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }
}
