using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase per-source connection limits (`source.connection.*` keys in `windows_meta`).
/// The four-key save runs in ONE transaction (legacy used four separate connections); values and
/// formats are preserved exactly, including negative stream counts and empty probed timestamps.
/// </summary>
public sealed class MobileSourceConnectionTestStore(MobileDatabase database) : ISourceConnectionTestStore
{
    private const string LimitPrefix = "source.connection.limit.";
    private const string ProbedPrefix = "source.connection.probed.";
    private const string AtLeastPrefix = "source.connection.atLeast.";
    private const string IgnorePrefix = "source.connection.ignore.";

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<ConnectionLimitInfo> LoadAsync(long sourceId, CancellationToken ct = default)
    {
        var id = Key(sourceId);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT `key`, `value` FROM windows_meta
             WHERE `key` IN ($limit, $probed, $atLeast, $ignore);
            """).Bind("$limit", LimitPrefix + id)
            .Bind("$probed", ProbedPrefix + id)
            .Bind("$atLeast", AtLeastPrefix + id)
            .Bind("$ignore", IgnorePrefix + id);

        var streams = 0;
        DateTimeOffset? probed = null;
        var atLeast = false;
        var ignore = false;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = reader.GetString(0);
            var value = reader.GetString(1);
            if (key == LimitPrefix + id)
            {
                streams = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 0;
            }
            else if (key == ProbedPrefix + id)
            {
                probed = long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                    : null;
            }
            else if (key == AtLeastPrefix + id)
            {
                atLeast = bool.TryParse(value, out var parsed) && parsed;
            }
            else
            {
                ignore = bool.TryParse(value, out var parsed) && parsed;
            }
        }

        return new ConnectionLimitInfo(streams, probed, atLeast, ignore);
    }

    public async Task SaveAsync(long sourceId, ConnectionLimitInfo info, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        var id = Key(sourceId);
        var probed = info.MeasuredAtUtc?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
                     ?? string.Empty;

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await UpsertCoreAsync(conn, LimitPrefix + id, info.Streams.ToString(CultureInfo.InvariantCulture), token).ConfigureAwait(false);
            await UpsertCoreAsync(conn, ProbedPrefix + id, probed, token).ConfigureAwait(false);
            await UpsertCoreAsync(conn, AtLeastPrefix + id, info.AtLeast.ToString(), token).ConfigureAwait(false);
            await UpsertCoreAsync(conn, IgnorePrefix + id, info.Ignore.ToString(), token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task RemoveSourceAsync(long sourceId, CancellationToken ct = default)
    {
        var id = Key(sourceId);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await using var command = conn.Command("""
                DELETE FROM windows_meta
                 WHERE `key` IN ($limit, $probed, $atLeast, $ignore);
                """).Bind("$limit", LimitPrefix + id)
                .Bind("$probed", ProbedPrefix + id)
                .Bind("$atLeast", AtLeastPrefix + id)
                .Bind("$ignore", IgnorePrefix + id);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private static string Key(long sourceId) =>
        sourceId.ToString(CultureInfo.InvariantCulture);

    private static async Task UpsertCoreAsync(SqliteConnection connection, string key, string value, CancellationToken ct)
    {
        await using var command = connection.Command("""
            INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
            ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
            """).Bind("$key", key).Bind("$value", value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
