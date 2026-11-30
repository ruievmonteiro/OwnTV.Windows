using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Queue and state of local VOD downloads.</summary>
public sealed class SqliteVodDownloadStore(StorageDatabase database) : IVodDownloadStore
{
    private readonly StorageDatabase _database = database;

    public async Task<IReadOnlyList<VodDownload>> ListAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, item_key, title, url, target_path, state, error, bytes_done,
                   bytes_total, added_at_ms, provider, speed_bps, eta_seconds, connections
            FROM vod_downloads
            ORDER BY added_at_ms DESC, id DESC;
            """;

        var result = new List<VodDownload>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(Read(reader));
        }

        return result;
    }

    public async Task<VodDownload?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, item_key, title, url, target_path, state, error, bytes_done,
                   bytes_total, added_at_ms, provider, speed_bps, eta_seconds, connections
            FROM vod_downloads WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task<VodDownload> AddAsync(VodDownload download, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(download);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO vod_downloads
                (item_key, title, url, target_path, state, error, bytes_done, bytes_total,
                 added_at_ms, provider, speed_bps, eta_seconds, connections)
            VALUES ($key, $title, $url, $target, $state, $error, $done, $total, $added,
                    $provider, $speed, $eta, $connections)
            RETURNING id;
            """;
        Add(command, download);
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        return download with { Id = id };
    }

    public async Task UpdateAsync(VodDownload download, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(download);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE vod_downloads
               SET state = $state, error = $error, bytes_done = $done, bytes_total = $total,
                   speed_bps = $speed, eta_seconds = $eta, connections = $connections
             WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", download.Id);
        command.Parameters.AddWithValue("$state", (int)download.State);
        command.Parameters.AddWithValue("$error", (object?)download.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$done", download.BytesDone);
        command.Parameters.AddWithValue("$total", (object?)download.BytesTotal ?? DBNull.Value);
        command.Parameters.AddWithValue("$speed", download.SpeedBytesPerSec);
        command.Parameters.AddWithValue("$eta", (object?)download.EtaSeconds ?? DBNull.Value);
        command.Parameters.AddWithValue("$connections", Math.Clamp(download.Connections, 0, 8));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM vod_downloads WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static void Add(SqliteCommand command, VodDownload download)
    {
        command.Parameters.AddWithValue("$key", download.ItemKey);
        command.Parameters.AddWithValue("$title", download.Title);
        command.Parameters.AddWithValue("$url", download.Url);
        command.Parameters.AddWithValue("$target", download.TargetPath);
        command.Parameters.AddWithValue("$state", (int)download.State);
        command.Parameters.AddWithValue("$error", (object?)download.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$done", download.BytesDone);
        command.Parameters.AddWithValue("$total", (object?)download.BytesTotal ?? DBNull.Value);
        command.Parameters.AddWithValue("$added", download.AddedAtMs == 0 ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : download.AddedAtMs);
        command.Parameters.AddWithValue("$provider", (object?)download.Provider ?? DBNull.Value);
        command.Parameters.AddWithValue("$speed", download.SpeedBytesPerSec);
        command.Parameters.AddWithValue("$eta", (object?)download.EtaSeconds ?? DBNull.Value);
        command.Parameters.AddWithValue("$connections", Math.Clamp(download.Connections, 0, 8));
    }

    private static VodDownload Read(System.Data.Common.DbDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        (VodDownloadState)reader.GetInt32(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.GetInt64(7),
        reader.IsDBNull(8) ? null : reader.GetInt64(8),
        reader.GetInt64(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.GetInt64(11),
        reader.IsDBNull(12) ? null : reader.GetInt64(12),
        reader.GetInt32(13));
}
