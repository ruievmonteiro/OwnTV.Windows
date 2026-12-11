using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>DownloadDao</c> (movies &amp; series episodes only, per profile). Flow-returning Room methods
/// are exposed as snapshot reads here: WPF has no Room <c>Flow</c>, so observing is a consumer concern and
/// the SQL/projection stays identical.
/// </summary>
public static class DownloadDao
{
    private const string Columns = "`id`, `profileId`, `mediaType`, `itemId`, `title`, `posterUrl`, `streamUrl`, `filePath`, `status`, `downloadedBytes`, `totalBytes`, `createdAt`, `updatedAt`, `reason`, `httpCode`";

    public static async Task<long> UpsertAsync(SqliteConnection connection, DownloadEntity download, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(download);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO downloads ({Columns}) VALUES ($id, $profileId, $mediaType, $itemId, $title, $posterUrl, $streamUrl, $filePath, $status, $downloadedBytes, $totalBytes, $createdAt, $updatedAt, $reason, $httpCode)")
            .Bind("$id", download.Id == 0 ? null : download.Id)
            .Bind("$profileId", download.ProfileId)
            .Bind("$mediaType", MobileConverters.ToDb(download.MediaType))
            .Bind("$itemId", download.ItemId)
            .Bind("$title", download.Title)
            .Bind("$posterUrl", download.PosterUrl)
            .Bind("$streamUrl", download.StreamUrl)
            .Bind("$filePath", download.FilePath)
            .Bind("$status", MobileConverters.ToDb(download.Status))
            .Bind("$downloadedBytes", download.DownloadedBytes)
            .Bind("$totalBytes", download.TotalBytes)
            .Bind("$createdAt", download.CreatedAt)
            .Bind("$updatedAt", download.UpdatedAt)
            .Bind("$reason", MobileConverters.ToDb(download.Reason))
            .Bind("$httpCode", download.HttpCode);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Room's <c>@Delete</c>: removes the row by its primary key.</summary>
    public static async Task DeleteAsync(SqliteConnection connection, DownloadEntity download, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(download);
        await using var command = connection
            .Command("DELETE FROM downloads WHERE id = $id")
            .Bind("$id", download.Id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<DownloadEntity?> GetByIdAsync(SqliteConnection connection, long id, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM downloads WHERE id = $id")
            .Bind("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapDownload(reader) : null;
    }

    public static async Task<List<DownloadEntity>> ObserveForProfileAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM downloads WHERE profileId = $profileId ORDER BY createdAt DESC")
            .Bind("$profileId", profileId);
        return await ReadListAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Episode downloads belonging to one series (for the series poster-panel aggregate status strip).</summary>
    public static async Task<List<DownloadEntity>> ObserveForSeriesAsync(SqliteConnection connection, long seriesId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                SELECT d.* FROM downloads d INNER JOIN episodes e ON e.id = d.itemId
                WHERE d.mediaType = 'EPISODE' AND e.seriesId = $seriesId
                """)
            .Bind("$seriesId", seriesId);
        return await ReadListAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<DownloadEntity>> ByStatusAsync(SqliteConnection connection, DownloadStatus status, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM downloads WHERE status = $status ORDER BY createdAt ASC")
            .Bind("$status", MobileConverters.ToDb(status));
        return await ReadListAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The download queue, oldest first. RUNNING counts as pending: a row is only left in that state when
    /// the process died mid-transfer, and it resumes from the partial file.
    /// </summary>
    public static async Task<List<DownloadEntity>> PendingAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM downloads WHERE status IN ('QUEUED', 'RUNNING') ORDER BY createdAt ASC");
        return await ReadListAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<int> CountAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT COUNT(*) FROM downloads WHERE profileId = $profileId")
            .Bind("$profileId", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    /// <summary>Every status change also sets the row's reason, so an old failure never outlives a retry.</summary>
    public static async Task UpdateProgressAsync(
        SqliteConnection connection,
        long id,
        DownloadStatus status,
        long downloaded,
        long total,
        long timestamp,
        DownloadReason? reason,
        int? httpCode,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                UPDATE downloads SET status = $status, downloadedBytes = $downloaded, totalBytes = $total,
                updatedAt = $timestamp, reason = $reason, httpCode = $httpCode WHERE id = $id
                """)
            .Bind("$status", MobileConverters.ToDb(status))
            .Bind("$downloaded", downloaded)
            .Bind("$total", total)
            .Bind("$timestamp", timestamp)
            .Bind("$reason", MobileConverters.ToDb(reason))
            .Bind("$httpCode", httpCode)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<List<DownloadEntity>> ReadListAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<DownloadEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapDownload(reader));
        }

        return rows;
    }
}
