using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IVodDownloadStore" /> on the Room <c>downloads</c> model (Wave 3):
/// persistence mirrors Mobile (per-profile rows keyed by media type + catalog row id, status text
/// via <see cref="DownloadDao" />), while the Windows transfer engine keeps its own logic in
/// <c>VodDownloadService</c>. Windows-only fields with no Room column (item key, provider,
/// speed/ETA/connections, free-text error, nullable total) live in
/// <c>windows_download_extensions</c> (migration v4).
///
/// Documented semantics: Room uniqueness is (profile, media type, item) — re-adding a download
/// for the same item replaces the row (new id), like Mobile. The port has no profile parameter, so
/// new rows use the active profile (falling back to the first profile); lists remain global like
/// the legacy store. Unresolvable item keys are stored with itemId 0 (extension keeps the key).
/// </summary>
public sealed class MobileVodDownloadStore(MobileDatabase database) : IVodDownloadStore
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<IReadOnlyList<VodDownload>> ListAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var downloads = await ReadAllAsync(connection, ct).ConfigureAwait(false);
        return downloads;
    }

    public async Task<VodDownload?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var entity = await DownloadDao.GetByIdAsync(connection, id, ct).ConfigureAwait(false);
        return entity is null ? null : await ToDownloadAsync(connection, entity, ct).ConfigureAwait(false);
    }

    public async Task<VodDownload> AddAsync(VodDownload download, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(download);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var profileId = await ResolveProfileIdAsync(conn, token).ConfigureAwait(false);
            var (mediaType, itemId) = await ResolveItemAsync(conn, download.ItemKey, token).ConfigureAwait(false);
            var createdAt = download.AddedAtMs == 0
                ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                : download.AddedAtMs;
            var entity = new DownloadEntity
            {
                ProfileId = profileId,
                MediaType = mediaType,
                ItemId = itemId,
                Title = download.Title,
                StreamUrl = download.Url,
                FilePath = download.TargetPath,
                Status = ToRoomStatus(download.State),
                DownloadedBytes = download.BytesDone,
                TotalBytes = download.BytesTotal ?? 0,
                CreatedAt = createdAt,
                UpdatedAt = createdAt,
            };
            var id = await DownloadDao.UpsertAsync(conn, entity, token).ConfigureAwait(false);
            await UpsertExtensionAsync(conn, id, download, token).ConfigureAwait(false);
            return download with { Id = id, AddedAtMs = createdAt };
        }, ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(VodDownload download, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(download);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var existing = await DownloadDao.GetByIdAsync(conn, download.Id, token).ConfigureAwait(false);
            if (existing is null)
            {
                return;
            }

            existing.Status = ToRoomStatus(download.State);
            existing.DownloadedBytes = download.BytesDone;
            existing.TotalBytes = download.BytesTotal ?? 0;
            existing.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await DownloadDao.UpsertAsync(conn, existing, token).ConfigureAwait(false);

            // Legacy UpdateAsync touches only state/error/bytes/speed/eta/connections.
            await using var extension = conn.Command("""
                INSERT INTO windows_download_extensions (downloadId, itemKey, speedBps, etaSeconds, connections, errorText, bytesTotal)
                VALUES ($id, $key, $speed, $eta, $connections, $error, $total)
                ON CONFLICT(downloadId) DO UPDATE SET
                    speedBps = excluded.speedBps,
                    etaSeconds = excluded.etaSeconds,
                    connections = excluded.connections,
                    errorText = excluded.errorText,
                    bytesTotal = excluded.bytesTotal;
                """).Bind("$id", download.Id)
                .Bind("$key", download.ItemKey)
                .Bind("$speed", download.SpeedBytesPerSec)
                .Bind("$eta", download.EtaSeconds)
                .Bind("$connections", Math.Clamp(download.Connections, 0, 8))
                .Bind("$error", download.Error)
                .Bind("$total", download.BytesTotal);
            await extension.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await DownloadDao.DeleteAsync(conn, new DownloadEntity { Id = id }, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async Task<List<VodDownload>> ReadAllAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.Command("""
            SELECT d.id, x.itemKey, d.title, d.streamUrl, d.filePath, d.status, x.errorText,
                   d.downloadedBytes, x.bytesTotal, d.createdAt, x.provider, x.speedBps, x.etaSeconds, x.connections
            FROM downloads d
            LEFT JOIN windows_download_extensions x ON x.downloadId = d.id
            ORDER BY d.createdAt DESC, d.id DESC;
            """);
        var result = new List<VodDownload>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(Read(reader));
        }

        return result;
    }

    private static async Task<VodDownload?> ToDownloadAsync(
        SqliteConnection connection,
        DownloadEntity entity,
        CancellationToken ct)
    {
        await using var command = connection.Command("""
            SELECT x.itemKey, x.errorText, x.bytesTotal, x.provider, x.speedBps, x.etaSeconds, x.connections
            FROM windows_download_extensions x WHERE x.downloadId = $id;
            """).Bind("$id", entity.Id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var itemKey = string.Empty;
        string? error = null;
        long? total = entity.TotalBytes == 0 ? null : entity.TotalBytes;
        string? provider = null;
        long speed = 0;
        long? eta = null;
        var connections = 0;
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            itemKey = reader.GetString(0);
            error = reader.IsDBNull(1) ? null : reader.GetString(1);
            total = reader.IsDBNull(2) ? null : reader.GetInt64(2);
            provider = reader.IsDBNull(3) ? null : reader.GetString(3);
            speed = reader.GetInt64(4);
            eta = reader.IsDBNull(5) ? null : reader.GetInt64(5);
            connections = reader.GetInt32(6);
        }

        return new VodDownload(
            entity.Id,
            itemKey,
            entity.Title,
            entity.StreamUrl,
            entity.FilePath ?? string.Empty,
            FromRoomStatus(entity.Status),
            error,
            entity.DownloadedBytes,
            total,
            entity.CreatedAt,
            provider,
            speed,
            eta,
            connections);
    }

    private static VodDownload Read(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
        FromRoomStatusText(reader.GetString(5)),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.GetInt64(7),
        reader.IsDBNull(8) ? null : reader.GetInt64(8),
        reader.GetInt64(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? 0 : reader.GetInt64(11),
        reader.IsDBNull(12) ? null : reader.GetInt64(12),
        reader.IsDBNull(13) ? 0 : reader.GetInt32(13));

    private static async Task UpsertExtensionAsync(
        SqliteConnection connection,
        long downloadId,
        VodDownload download,
        CancellationToken ct)
    {
        await using var command = connection.Command("""
            INSERT INTO windows_download_extensions (downloadId, itemKey, provider, speedBps, etaSeconds, connections, errorText, bytesTotal)
            VALUES ($id, $key, $provider, $speed, $eta, $connections, $error, $total)
            ON CONFLICT(downloadId) DO UPDATE SET
                itemKey = excluded.itemKey,
                provider = excluded.provider,
                speedBps = excluded.speedBps,
                etaSeconds = excluded.etaSeconds,
                connections = excluded.connections,
                errorText = excluded.errorText,
                bytesTotal = excluded.bytesTotal;
            """).Bind("$id", downloadId)
            .Bind("$key", download.ItemKey)
            .Bind("$provider", download.Provider)
            .Bind("$speed", download.SpeedBytesPerSec)
            .Bind("$eta", download.EtaSeconds)
            .Bind("$connections", Math.Clamp(download.Connections, 0, 8))
            .Bind("$error", download.Error)
            .Bind("$total", download.BytesTotal);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<long> ResolveProfileIdAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using (var active = connection.Command("""
            SELECT `value` FROM windows_meta WHERE `key` = 'active_profile_id';
            """))
        {
            var value = await active.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (value is not null and not DBNull &&
                long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out var activeId))
            {
                await using var exists = connection.Command("SELECT COUNT(*) FROM profiles WHERE id = $id")
                    .Bind("$id", activeId);
                if (Convert.ToInt64(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0)
                {
                    return activeId;
                }
            }
        }

        await using var first = connection.Command("SELECT MIN(id) FROM profiles;");
        var firstValue = await first.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return firstValue is null or DBNull
            ? throw new InvalidOperationException("Cannot store a download: no profile exists.")
            : Convert.ToInt64(firstValue, CultureInfo.InvariantCulture);
    }

    /// <summary>Resolves a legacy item key to (media type, catalog row id); unresolved → (Movie, 0).</summary>
    private static async Task<(MediaType Type, long ItemId)> ResolveItemAsync(
        SqliteConnection connection,
        string itemKey,
        CancellationToken ct)
    {
        if (!VodKey.TryParse(itemKey, out var key))
        {
            return (MediaType.Movie, 0);
        }

        await using (var episode = connection.Command("""
            SELECT e.id FROM episodes e
            JOIN series s ON s.id = e.seriesId
            WHERE s.sourceId = $source
              AND $native = s.remoteId || ':' || COALESCE(e.remoteId, 's' || e.seasonNumber || 'e' || e.episodeNumber)
            LIMIT 1;
            """).Bind("$source", key.SourceId).Bind("$native", key.NativeId))
        {
            var value = await episode.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (value is not null and not DBNull)
            {
                return (MediaType.Episode, Convert.ToInt64(value, CultureInfo.InvariantCulture));
            }
        }

        foreach (var (type, table) in new[] { (MediaType.Series, "series"), (MediaType.Movie, "movies") })
        {
            await using var command = connection.Command($"""
                SELECT id FROM {table} WHERE sourceId = $source AND remoteId = $native LIMIT 1;
                """).Bind("$source", key.SourceId).Bind("$native", key.NativeId);
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (value is not null and not DBNull)
            {
                return (type, Convert.ToInt64(value, CultureInfo.InvariantCulture));
            }
        }

        return (MediaType.Movie, 0);
    }

    private static DownloadStatus ToRoomStatus(VodDownloadState state) => state switch
    {
        VodDownloadState.Queued => DownloadStatus.Queued,
        VodDownloadState.Downloading => DownloadStatus.Running,
        VodDownloadState.Paused => DownloadStatus.Paused,
        VodDownloadState.Completed => DownloadStatus.Completed,
        VodDownloadState.Failed => DownloadStatus.Failed,
        _ => DownloadStatus.Queued,
    };

    private static VodDownloadState FromRoomStatus(DownloadStatus status) => status switch
    {
        DownloadStatus.Queued => VodDownloadState.Queued,
        DownloadStatus.Running => VodDownloadState.Downloading,
        DownloadStatus.Paused => VodDownloadState.Paused,
        DownloadStatus.Completed => VodDownloadState.Completed,
        DownloadStatus.Failed => VodDownloadState.Failed,
        _ => VodDownloadState.Queued,
    };

    private static VodDownloadState FromRoomStatusText(string status) => status switch
    {
        "RUNNING" => VodDownloadState.Downloading,
        "PAUSED" => VodDownloadState.Paused,
        "COMPLETED" => VodDownloadState.Completed,
        "FAILED" => VodDownloadState.Failed,
        _ => VodDownloadState.Queued,
    };
}
