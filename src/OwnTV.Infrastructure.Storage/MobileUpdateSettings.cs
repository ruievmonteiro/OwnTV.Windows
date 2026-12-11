using System.Globalization;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>MobileDatabase update preferences (`update.*` keys in `windows_meta`); legacy semantics preserved incl. the "1"/"0" bool format.</summary>
public sealed class MobileUpdateSettings(MobileDatabase database) : IUpdateSettingsStore
{
    private const string AutoCheckKey = "update.autoCheckEnabled";
    private const string LastCheckKey = "update.lastCheckUtcMs";
    private const string SkippedKey = "update.skippedVersion";

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<UpdateSettings> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT `key`, `value` FROM windows_meta WHERE `key` LIKE 'update.%';
            """);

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
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            foreach (var (name, text) in new[]
                     {
                         (AutoCheckKey, settings.AutoCheckEnabled ? "1" : "0"),
                         (LastCheckKey, settings.LastCheckUtcMs.ToString(CultureInfo.InvariantCulture)),
                         (SkippedKey, settings.SkippedVersion ?? string.Empty),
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

    private static string NormalizeBool(string value) => value switch
    {
        "1" => bool.TrueString,
        "0" => bool.FalseString,
        _ => value,
    };
}
