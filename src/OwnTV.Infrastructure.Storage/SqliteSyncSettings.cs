using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Local Sync preferences stored as key/value rows in the settings table.</summary>
public sealed class SqliteSyncSettings(StorageDatabase database) : ISyncSettingsStore
{
    private const string EnabledKey = "sync.enabled";
    private const string PortKey = "sync.port";
    private const string GapKey = "sync.gapMs";
    private const string SectionsKey = "sync.sections";
    private const string ProtocolKey = "sync.protocol";

    private readonly StorageDatabase _database = database;

    public async Task<SyncPreferences> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM settings WHERE key LIKE 'sync.%';";

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            values[reader.GetString(0)] = reader.GetString(1);
        }

        var defaults = SyncPreferences.Default;
        return new SyncPreferences(
            AutoSyncEnabled: values.TryGetValue(EnabledKey, out var enabled)
                ? bool.TryParse(enabled, out var parsedEnabled) && parsedEnabled
                : defaults.AutoSyncEnabled,
            Port: values.TryGetValue(PortKey, out var port) && int.TryParse(port, out var parsedPort)
                ? parsedPort
                : defaults.Port,
            GapMs: values.TryGetValue(GapKey, out var gap) && long.TryParse(gap, out var parsedGap)
                ? Math.Max(15_000, parsedGap)
                : defaults.GapMs,
            Sections: values.TryGetValue(SectionsKey, out var sections)
                ? ParseSections(sections, defaults.Sections)
                : defaults.Sections,
            Protocol: values.TryGetValue(ProtocolKey, out var protocol) &&
                      Enum.TryParse<SyncProtocolMode>(protocol, ignoreCase: true, out var parsedProtocol)
                ? parsedProtocol
                : defaults.Protocol);
    }

    public async Task SaveAsync(SyncPreferences preferences, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(preferences);

        if (preferences.Port is < 1 or > 65_535)
        {
            throw new ArgumentOutOfRangeException(nameof(preferences), "Sync port must be between 1 and 65535.");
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
                     (EnabledKey, preferences.AutoSyncEnabled ? "true" : "false"),
                     (PortKey, preferences.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                     (GapKey, Math.Max(15_000, preferences.GapMs).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                     (SectionsKey, string.Join(',', preferences.Sections.Select(section => section.ToString()))),
                     (ProtocolKey, preferences.Protocol.ToString())
                 })
        {
            key.Value = name;
            value.Value = text;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static HashSet<BackupSection> ParseSections(string value, IReadOnlySet<BackupSection> fallback)
    {
        var parsed = value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(section => Enum.TryParse<BackupSection>(section, ignoreCase: true, out var result) ? result : (BackupSection?)null)
            .Where(section => section is not null)
            .Select(section => section!.Value)
            .ToHashSet();

        return parsed.Count > 0 ? parsed : fallback.ToHashSet();
    }
}
