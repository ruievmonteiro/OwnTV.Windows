using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="ISyncStateStore" /> on <c>windows_sync_devices</c> /
/// <c>windows_sync_agreements</c> / <c>windows_sync_nonces</c> (migration v7), mirroring the legacy
/// store semantics exactly: same ordering, same due-agreement JOIN, same nonce insert-or-ignore +
/// prune-on-insert policy (now inside the same transaction as the insert).
/// </summary>
public sealed class MobileSyncStateStore(MobileDatabase database) : ISyncStateStore
{
    private const long NonceRetentionMs = 24 * 60 * 60 * 1000L;

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<PairedDevice?> GetPairedAsync(string deviceId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT deviceId, name, secret, address, port, pairedAtMs
            FROM windows_sync_devices WHERE deviceId = $id;
            """).Bind("$id", deviceId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadDevice(reader) : null;
    }

    public async Task<IReadOnlyList<PairedDevice>> ListPairedAsync(CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT deviceId, name, secret, address, port, pairedAtMs
            FROM windows_sync_devices ORDER BY name, deviceId;
            """);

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
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await using var command = conn.Command("""
                INSERT INTO windows_sync_devices (deviceId, name, secret, address, port, pairedAtMs)
                VALUES ($id, $name, $secret, $address, $port, $paired)
                ON CONFLICT (deviceId) DO UPDATE SET
                    name = excluded.name,
                    secret = excluded.secret,
                    address = excluded.address,
                    port = excluded.port,
                    pairedAtMs = excluded.pairedAtMs;
                """).Bind("$id", device.DeviceId)
                .Bind("$name", device.Name)
                .Bind("$secret", device.Secret)
                .Bind("$address", device.Address)
                .Bind("$port", device.Port)
                .Bind("$paired", device.PairedAtUtc.ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task RemovePairedAsync(string deviceId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await using var command = conn.Command("DELETE FROM windows_sync_devices WHERE deviceId = $id;")
                .Bind("$id", deviceId);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<AutoSyncAgreement?> GetAgreementAsync(string deviceId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT deviceId, sections, localProfileId, theirProfileName, gapMs,
                   lastAttemptMs, lastSuccessMs, failures
            FROM windows_sync_agreements WHERE deviceId = $id;
            """).Bind("$id", deviceId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadAgreement(reader) : null;
    }

    public async Task<IReadOnlyList<AutoSyncAgreement>> ListDueAgreementsAsync(long nowUtcMs, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT a.deviceId, a.sections, a.localProfileId, a.theirProfileName, a.gapMs,
                   a.lastAttemptMs, a.lastSuccessMs, a.failures
            FROM windows_sync_agreements a
            JOIN windows_sync_devices d ON d.deviceId = a.deviceId
            ORDER BY a.lastAttemptMs, a.deviceId;
            """);

        var agreements = new List<AutoSyncAgreement>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var agreement = ReadAgreement(reader);
            if (agreement.IsDue(nowUtcMs))
            {
                agreements.Add(agreement);
            }
        }

        return agreements;
    }

    public async Task UpsertAgreementAsync(AutoSyncAgreement agreement, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agreement);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await using var command = conn.Command("""
                INSERT INTO windows_sync_agreements (
                    deviceId, sections, localProfileId, theirProfileName, gapMs,
                    lastAttemptMs, lastSuccessMs, failures)
                VALUES ($id, $sections, $profile, $theirProfile, $gap, $attempt, $success, $failures)
                ON CONFLICT (deviceId) DO UPDATE SET
                    sections = excluded.sections,
                    localProfileId = excluded.localProfileId,
                    theirProfileName = excluded.theirProfileName,
                    gapMs = excluded.gapMs,
                    lastAttemptMs = excluded.lastAttemptMs,
                    lastSuccessMs = excluded.lastSuccessMs,
                    failures = excluded.failures;
                """).Bind("$id", agreement.DeviceId)
                .Bind("$sections", string.Join(',', agreement.Sections.Select(section => section.ToString())))
                .Bind("$profile", agreement.LocalProfileId)
                .Bind("$theirProfile", agreement.TheirProfileName)
                .Bind("$gap", agreement.GapMs)
                .Bind("$attempt", agreement.LastAttemptAtUtcMs)
                .Bind("$success", agreement.LastSuccessAtUtcMs)
                .Bind("$failures", agreement.Failures);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task RemoveAgreementAsync(string deviceId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await using var command = conn.Command("DELETE FROM windows_sync_agreements WHERE deviceId = $id;")
                .Bind("$id", deviceId);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<bool> TryRememberNonceAsync(string nonce, long receivedAtUtcMs, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nonce);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await using var command = conn.Command("""
                INSERT INTO windows_sync_nonces (nonce, receivedAtMs) VALUES ($nonce, $at)
                ON CONFLICT (nonce) DO NOTHING;
                """).Bind("$nonce", nonce).Bind("$at", receivedAtUtcMs);
            var inserted = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);

            if (inserted > 0)
            {
                await using var prune = conn.Command("DELETE FROM windows_sync_nonces WHERE receivedAtMs < $cutoff;")
                    .Bind("$cutoff", receivedAtUtcMs - NonceRetentionMs);
                await prune.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            return inserted > 0;
        }, ct).ConfigureAwait(false);
    }

    private static PairedDevice ReadDevice(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt32(4),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)));

    private static AutoSyncAgreement ReadAgreement(SqliteDataReader reader) =>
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
