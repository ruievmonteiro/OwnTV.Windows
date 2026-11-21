using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// SQLite-backed replicated facts. Rows are keyed by (section, entity_key) and carry the
/// same version stamp the merge engine compares, so applying a stale payload is a no-op.
/// </summary>
public sealed class SqliteSyncPayloadStore(StorageDatabase database) : ISyncPayloadStore
{
    private const int SchemaVersion = 1;

    private readonly StorageDatabase _database = database;

    public async Task<BackupPayload> ExportAsync(CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT section, entity_key, json, updated_at_ms, device_id, deleted
            FROM sync_facts
            ORDER BY section, entity_key;
            """;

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
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO sync_facts (section, entity_key, json, updated_at_ms, device_id, deleted)
            VALUES ($section, $key, $json, $stamp, $device, $deleted)
            ON CONFLICT (section, entity_key) DO UPDATE SET
                json = excluded.json,
                updated_at_ms = excluded.updated_at_ms,
                device_id = excluded.device_id,
                deleted = excluded.deleted
            WHERE excluded.updated_at_ms > sync_facts.updated_at_ms
               OR (excluded.updated_at_ms = sync_facts.updated_at_ms
                   AND excluded.deleted = 1 AND sync_facts.deleted = 0)
               OR (excluded.updated_at_ms = sync_facts.updated_at_ms
                   AND excluded.deleted = sync_facts.deleted
                   AND excluded.device_id > sync_facts.device_id);
            """;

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
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }
}
