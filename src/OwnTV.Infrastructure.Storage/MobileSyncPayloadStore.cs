using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="ISyncPayloadStore" /> on <c>windows_sync_facts</c> (migration v7),
/// mirroring the legacy store exactly: export ordered by (section, entity_key) including deleted
/// rows, schema version 1, empty assets; apply in one transaction with the legacy conflict rule
/// (newer stamp wins; on equal stamp a tombstone beats a live row; then greater device id wins).
/// </summary>
public sealed class MobileSyncPayloadStore(MobileDatabase database) : ISyncPayloadStore
{
    private const int SchemaVersion = 1;

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<BackupPayload> ExportAsync(CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT section, entityKey, json, updatedAtMs, deviceId, deleted
            FROM windows_sync_facts
            ORDER BY section, entityKey;
            """);

        var sections = new Dictionary<BackupSection, List<Fact>>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (!Enum.TryParse<BackupSection>(reader.GetString(0), ignoreCase: true, out var section))
            {
                continue;
            }

            if (!sections.TryGetValue(section, out var facts))
            {
                facts = [];
                sections[section] = facts;
            }

            facts.Add(new Fact(
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetString(4),
                reader.GetBoolean(5)));
        }

        return new BackupPayload(
            SchemaVersion,
            sections.ToDictionary(
                pair => pair.Key,
                pair => new SectionData(pair.Key, pair.Value),
                EqualityComparer<BackupSection>.Default),
            new Dictionary<string, byte[]>(StringComparer.Ordinal));
    }

    public async Task ApplyAsync(BackupPayload payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await using var command = conn.Command("""
                INSERT INTO windows_sync_facts (section, entityKey, json, updatedAtMs, deviceId, deleted)
                VALUES ($section, $key, $json, $stamp, $device, $deleted)
                ON CONFLICT (section, entityKey) DO UPDATE SET
                    json = excluded.json,
                    updatedAtMs = excluded.updatedAtMs,
                    deviceId = excluded.deviceId,
                    deleted = excluded.deleted
                WHERE excluded.updatedAtMs > windows_sync_facts.updatedAtMs
                   OR (excluded.updatedAtMs = windows_sync_facts.updatedAtMs
                       AND excluded.deleted = 1 AND windows_sync_facts.deleted = 0)
                   OR (excluded.updatedAtMs = windows_sync_facts.updatedAtMs
                       AND excluded.deleted = windows_sync_facts.deleted
                       AND excluded.deviceId > windows_sync_facts.deviceId);
                """);

            var section = command.Parameters.Add("$section", SqliteType.Text);
            var key = command.Parameters.Add("$key", SqliteType.Text);
            var json = command.Parameters.Add("$json", SqliteType.Text);
            var stamp = command.Parameters.Add("$stamp", SqliteType.Integer);
            var device = command.Parameters.Add("$device", SqliteType.Text);
            var deleted = command.Parameters.Add("$deleted", SqliteType.Integer);

            foreach (var (sectionName, data) in payload.Sections)
            {
                foreach (var fact in data.Facts)
                {
                    section.Value = sectionName.ToString();
                    key.Value = fact.EntityKey;
                    json.Value = fact.Json;
                    stamp.Value = fact.UpdatedAtUtcMs;
                    device.Value = fact.DeviceId;
                    deleted.Value = fact.Deleted ? 1 : 0;
                    await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }
        }, ct).ConfigureAwait(false);
    }
}
