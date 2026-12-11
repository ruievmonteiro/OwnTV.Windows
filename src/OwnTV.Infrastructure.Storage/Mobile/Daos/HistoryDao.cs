using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>HistoryDao</c>. Flow-returning Room methods are exposed as snapshot reads here: WPF has
/// no Room <c>Flow</c>, so observing is a consumer concern and the SQL/projection stays identical.
/// </summary>
public static class HistoryDao
{
    private const string Columns = "`id`, `profileId`, `mediaType`, `itemId`, `watchedAt`";

    /// <summary>One row per (profile, type, item); REPLACE bumps <c>watchedAt</c> via the unique index.</summary>
    public static async Task RecordAsync(SqliteConnection connection, WatchHistoryEntity entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO watch_history ({Columns}) VALUES ($id, $profileId, $mediaType, $itemId, $watchedAt)")
            .Bind("$id", entry.Id == 0 ? null : entry.Id)
            .Bind("$profileId", entry.ProfileId)
            .Bind("$mediaType", MobileConverters.ToDb(entry.MediaType))
            .Bind("$itemId", entry.ItemId)
            .Bind("$watchedAt", entry.WatchedAt);
        await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The merge write: insert when absent, never moving an existing <c>watchedAt</c> — paired with
    /// <see cref="BumpIfNewerAsync"/> inside the resolver's own transaction.
    /// </summary>
    public static async Task InsertIfAbsentAsync(SqliteConnection connection, WatchHistoryEntity entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await using var command = connection
            .Command($"INSERT OR IGNORE INTO watch_history ({Columns}) VALUES ($id, $profileId, $mediaType, $itemId, $watchedAt)")
            .Bind("$id", entry.Id == 0 ? null : entry.Id)
            .Bind("$profileId", entry.ProfileId)
            .Bind("$mediaType", MobileConverters.ToDb(entry.MediaType))
            .Bind("$itemId", entry.ItemId)
            .Bind("$watchedAt", entry.WatchedAt);
        await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Moves <c>watchedAt</c> forward, never back. The <c>&lt;</c> is the whole rule.</summary>
    public static async Task BumpIfNewerAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, long at, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                UPDATE watch_history SET watchedAt = $at
                WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId AND watchedAt < $at
                """)
            .Bind("$at", at)
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task RemoveAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM watch_history WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes the row only when it is older than <c>at</c> — the local-sync merge rule for an incoming
    /// deletion. Returns the number of rows removed.
    /// </summary>
    public static async Task<int> RemoveIfOlderThanAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, long at, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM watch_history WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId AND watchedAt <= $at")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId)
            .Bind("$at", at);
        return await command.ExecuteCountAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The episode rows belonging to one series — removed alongside the show's own row.</summary>
    public static async Task RemoveSeriesEpisodesAsync(SqliteConnection connection, long profileId, long seriesId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                DELETE FROM watch_history WHERE profileId = $profileId AND mediaType = 'EPISODE'
                AND itemId IN (SELECT id FROM episodes WHERE seriesId = $seriesId)
                """)
            .Bind("$profileId", profileId)
            .Bind("$seriesId", seriesId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task ClearAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM watch_history WHERE profileId = $profileId")
            .Bind("$profileId", profileId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Clear just one media type (Live / Movie / Series) for a profile.</summary>
    public static async Task ClearTypeAsync(SqliteConnection connection, long profileId, MediaType type, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM watch_history WHERE profileId = $profileId AND mediaType = $type")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>When it was last watched — the dry run compares it against an incoming deletion.</summary>
    public static async Task<long?> WatchedAtAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT watchedAt FROM watch_history WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetNullableInt64(0) : null;
    }

    /// <summary>Does this row already exist? The dry run before a sync counts what is genuinely new.</summary>
    public static async Task<bool> ExistsAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT EXISTS(SELECT 1 FROM watch_history WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId)")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) && reader.GetInt64(0) != 0;
    }

    public static async Task<int> CountAsync(SqliteConnection connection, long profileId, MediaType type, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT COUNT(*) FROM watch_history WHERE profileId = $profileId AND mediaType = $type")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    /// <summary>The single most-recently-watched item (any type) — drives the top-bar Continue chip.</summary>
    public static async Task<WatchHistoryEntity?> ObserveMostRecentAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM watch_history WHERE profileId = $profileId ORDER BY watchedAt DESC LIMIT 1")
            .Bind("$profileId", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapWatchHistory(reader) : null;
    }

    /// <summary>The most-recently-watched item of one type — the TV rail's details line.</summary>
    public static async Task<WatchHistoryEntity?> ObserveMostRecentOfTypeAsync(SqliteConnection connection, long profileId, MediaType type, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM watch_history WHERE profileId = $profileId AND mediaType = $type ORDER BY watchedAt DESC LIMIT 1")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapWatchHistory(reader) : null;
    }

    /// <summary>One profile's history rows, so a "clear" can record each deletion before it happens.</summary>
    public static async Task<List<WatchHistoryEntity>> GetForProfileAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM watch_history WHERE profileId = $profileId")
            .Bind("$profileId", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<WatchHistoryEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapWatchHistory(reader));
        }

        return rows;
    }

    public static async Task<List<WatchHistoryEntity>> GetForProfileTypeAsync(SqliteConnection connection, long profileId, MediaType type, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM watch_history WHERE profileId = $profileId AND mediaType = $type")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<WatchHistoryEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapWatchHistory(reader));
        }

        return rows;
    }

    /// <summary>The episodes of one series that are in history — the ids whose removal has to be recorded.</summary>
    public static async Task<List<long>> EpisodeIdsInHistoryAsync(SqliteConnection connection, long profileId, long seriesId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                SELECT itemId FROM watch_history WHERE profileId = $profileId AND mediaType = 'EPISODE'
                AND itemId IN (SELECT id FROM episodes WHERE seriesId = $seriesId)
                """)
            .Bind("$profileId", profileId)
            .Bind("$seriesId", seriesId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<long>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetInt64(0));
        }

        return rows;
    }

    /// <summary>Everything, for Backup &amp; Restore.</summary>
    public static async Task<List<WatchHistoryEntity>> GetAllOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM watch_history");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<WatchHistoryEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapWatchHistory(reader));
        }

        return rows;
    }

    /// <summary>User-data rows tied to one source, already joined to stable content keys.</summary>
    public static async Task<List<UserDataExportRow>> ExportRowsForSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                SELECT h.profileId AS profileId, h.mediaType AS mediaType, h.itemId AS itemId,
                    COALESCE(c.sourceId, m.sourceId, s.sourceId, episodeSeries.sourceId) AS sourceId,
                    COALESCE(c.remoteId, m.remoteId, s.remoteId, e.remoteId) AS remoteId,
                    COALESCE(c.name, m.name, s.name) AS name,
                    episodeSeries.remoteId AS seriesRemoteId, episodeSeries.name AS seriesName,
                    e.seasonNumber AS seasonNumber, e.episodeNumber AS episodeNumber,
                    h.watchedAt AS at, 0 AS positionMs, 0 AS durationMs
                FROM watch_history h
                LEFT JOIN channels c ON h.mediaType = 'LIVE' AND h.itemId = c.id
                LEFT JOIN movies m ON h.mediaType = 'MOVIE' AND h.itemId = m.id
                LEFT JOIN series s ON h.mediaType = 'SERIES' AND h.itemId = s.id
                LEFT JOIN episodes e ON h.mediaType = 'EPISODE' AND h.itemId = e.id
                LEFT JOIN series episodeSeries ON e.seriesId = episodeSeries.id
                WHERE c.sourceId = $sourceId OR m.sourceId = $sourceId OR s.sourceId = $sourceId OR episodeSeries.sourceId = $sourceId
                """)
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<UserDataExportRow>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(FavoriteDao.MapUserDataExportRow(reader));
        }

        return rows;
    }

    public static async Task PurgeSnapshotOrphanAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                DELETE FROM watch_history WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId AND (
                ($type = 'LIVE'   AND itemId NOT IN (SELECT id FROM channels)) OR
                ($type = 'MOVIE'  AND itemId NOT IN (SELECT id FROM movies))   OR
                ($type = 'SERIES' AND itemId NOT IN (SELECT id FROM series))  OR
                ($type = 'EPISODE' AND itemId NOT IN (SELECT id FROM episodes))
                )
                """)
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Drops history rows orphaned by a re-sync (see FavoriteDao.purgeOrphans); episodes excluded.</summary>
    public static async Task PurgeOrphansAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command(
            """
            DELETE FROM watch_history WHERE
            (mediaType = 'LIVE'   AND itemId NOT IN (SELECT id FROM channels)) OR
            (mediaType = 'MOVIE'  AND itemId NOT IN (SELECT id FROM movies))   OR
            (mediaType = 'SERIES' AND itemId NOT IN (SELECT id FROM series))
            """);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
