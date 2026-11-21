using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>SQLite implementation of the port owned by Sync.Local.</summary>
public sealed class SqliteSyncStateStore(StorageDatabase database) : ISyncStateStore
{
    private const long NonceRetentionMs = 24 * 60 * 60 * 1000L;

    private readonly StorageDatabase _database = database;

    public async Task<PairedDevice?> GetPairedAsync(string deviceId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT device_id, name, secret, address, port, paired_at_ms
            FROM paired_devices WHERE device_id = $id;
            """;
        command.Parameters.AddWithValue("$id", deviceId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadDevice(reader) : null;
    }

    public async Task<IReadOnlyList<PairedDevice>> ListPairedAsync(CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT device_id, name, secret, address, port, paired_at_ms
            FROM paired_devices ORDER BY name, device_id;
            """;

        var devices = new List<PairedDevice>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            devices.Add(ReadDevice(reader));
        }

        return devices;
    }

    public async Task UpsertPairedAsync(PairedDevice device, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(device);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO paired_devices (device_id, name, secret, address, port, paired_at_ms)
            VALUES ($id, $name, $secret, $address, $port, $paired)
            ON CONFLICT (device_id) DO UPDATE SET
                name = excluded.name,
                secret = excluded.secret,
                address = excluded.address,
                port = excluded.port,
                paired_at_ms = excluded.paired_at_ms;
            """;
        command.Parameters.AddWithValue("$id", device.DeviceId);
        command.Parameters.AddWithValue("$name", device.Name);
        command.Parameters.AddWithValue("$secret", device.Secret);
        command.Parameters.AddWithValue("$address", device.Address);
        command.Parameters.AddWithValue("$port", device.Port);
        command.Parameters.AddWithValue("$paired", device.PairedAtUtc.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task RemovePairedAsync(string deviceId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM paired_devices WHERE device_id = $id;";
        command.Parameters.AddWithValue("$id", deviceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<AutoSyncAgreement?> GetAgreementAsync(string deviceId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT device_id, sections, local_profile_id, their_profile_name, gap_ms,
                   last_attempt_ms, last_success_ms, failures
            FROM auto_sync_agreements WHERE device_id = $id;
            """;
        command.Parameters.AddWithValue("$id", deviceId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadAgreement(reader) : null;
    }

    public async Task<IReadOnlyList<AutoSyncAgreement>> ListDueAgreementsAsync(long nowUtcMs, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.device_id, a.sections, a.local_profile_id, a.their_profile_name, a.gap_ms,
                   a.last_attempt_ms, a.last_success_ms, a.failures
            FROM auto_sync_agreements a
            JOIN paired_devices d ON d.device_id = a.device_id
            WHERE a.last_attempt_ms + a.gap_ms <= $now
            ORDER BY a.last_attempt_ms, a.device_id;
            """;
        command.Parameters.AddWithValue("$now", nowUtcMs);

        var agreements = new List<AutoSyncAgreement>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            agreements.Add(ReadAgreement(reader));
        }

        return agreements;
    }

    public async Task UpsertAgreementAsync(AutoSyncAgreement agreement, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agreement);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO auto_sync_agreements (
                device_id, sections, local_profile_id, their_profile_name, gap_ms,
                last_attempt_ms, last_success_ms, failures)
            VALUES ($id, $sections, $profile, $theirProfile, $gap, $attempt, $success, $failures)
            ON CONFLICT (device_id) DO UPDATE SET
                sections = excluded.sections,
                local_profile_id = excluded.local_profile_id,
                their_profile_name = excluded.their_profile_name,
                gap_ms = excluded.gap_ms,
                last_attempt_ms = excluded.last_attempt_ms,
                last_success_ms = excluded.last_success_ms,
                failures = excluded.failures;
            """;
        command.Parameters.AddWithValue("$id", agreement.DeviceId);
        command.Parameters.AddWithValue("$sections", string.Join(',', agreement.Sections.Select(section => section.ToString())));
        command.Parameters.AddWithValue("$profile", agreement.LocalProfileId);
        command.Parameters.AddWithValue("$theirProfile", agreement.TheirProfileName);
        command.Parameters.AddWithValue("$gap", agreement.GapMs);
        command.Parameters.AddWithValue("$attempt", agreement.LastAttemptAtUtcMs);
        command.Parameters.AddWithValue("$success", agreement.LastSuccessAtUtcMs);
        command.Parameters.AddWithValue("$failures", agreement.Failures);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task RemoveAgreementAsync(string deviceId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM auto_sync_agreements WHERE device_id = $id;";
        command.Parameters.AddWithValue("$id", deviceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> TryRememberNonceAsync(string nonce, long receivedAtUtcMs, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nonce);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO sync_nonces (nonce, received_at_ms) VALUES ($nonce, $at)
            ON CONFLICT (nonce) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$nonce", nonce);
        command.Parameters.AddWithValue("$at", receivedAtUtcMs);
        var inserted = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        if (inserted > 0)
        {
            await using var prune = connection.CreateCommand();
            prune.CommandText = "DELETE FROM sync_nonces WHERE received_at_ms < $cutoff;";
            prune.Parameters.AddWithValue("$cutoff", receivedAtUtcMs - NonceRetentionMs);
            await prune.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return inserted > 0;
    }

    private static PairedDevice ReadDevice(Microsoft.Data.Sqlite.SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt32(4),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)));

    private static AutoSyncAgreement ReadAgreement(Microsoft.Data.Sqlite.SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            ParseSections(reader.GetString(1)),
            reader.GetInt64(2),
            reader.GetString(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt32(7));

    private static HashSet<string> ParseSections(string value) =>
        new(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal);
}
