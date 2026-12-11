using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>ProgressDao</c>. Flow-returning Room methods are exposed as snapshot reads here: WPF has
/// no Room <c>Flow</c>, so observing is a consumer concern and the SQL/projection stays identical.
/// </summary>
public static class ProgressDao
{
    private const string Columns = "`id`, `profileId`, `mediaType`, `itemId`, `positionMs`, `durationMs`, `updatedAt`";

    /// <summary>One row per (profile, type, item); REPLACE updates position via the unique index.</summary>
    public static async Task SaveAsync(SqliteConnection connection, PlaybackProgressEntity progress, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO playback_progress ({Columns}) VALUES ($id, $profileId, $mediaType, $itemId, $positionMs, $durationMs, $updatedAt)")
            .Bind("$id", progress.Id == 0 ? null : progress.Id)
            .Bind("$profileId", progress.ProfileId)
            .Bind("$mediaType", MobileConverters.ToDb(progress.MediaType))
            .Bind("$itemId", progress.ItemId)
            .Bind("$positionMs", progress.PositionMs)
            .Bind("$durationMs", progress.DurationMs)
            .Bind("$updatedAt", progress.UpdatedAt);
        await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The merge write: insert when absent, never overwriting a newer local position — paired with
    /// <see cref="UpdateIfNewerAsync"/> inside the resolver's own transaction.
    /// </summary>
    public static async Task InsertIfAbsentAsync(SqliteConnection connection, PlaybackProgressEntity progress, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        await using var command = connection
            .Command($"INSERT OR IGNORE INTO playback_progress ({Columns}) VALUES ($id, $profileId, $mediaType, $itemId, $positionMs, $durationMs, $updatedAt)")
            .Bind("$id", progress.Id == 0 ? null : progress.Id)
            .Bind("$profileId", progress.ProfileId)
            .Bind("$mediaType", MobileConverters.ToDb(progress.MediaType))
            .Bind("$itemId", progress.ItemId)
            .Bind("$positionMs", progress.PositionMs)
            .Bind("$durationMs", progress.DurationMs)
            .Bind("$updatedAt", progress.UpdatedAt);
        await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Overwrites the position only when <c>at</c> is later than the one already stored.</summary>
    public static async Task UpdateIfNewerAsync(
        SqliteConnection connection,
        long profileId,
        MediaType type,
        long itemId,
        long positionMs,
        long durationMs,
        long at,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                UPDATE playback_progress SET positionMs = $positionMs, durationMs = $durationMs, updatedAt = $at
                WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId AND updatedAt < $at
                """)
            .Bind("$positionMs", positionMs)
            .Bind("$durationMs", durationMs)
            .Bind("$at", at)
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static Task<PlaybackProgressEntity?> ObserveAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct = default) =>
        GetRowAsync(connection, profileId, type, itemId, ct);

    public static Task<PlaybackProgressEntity?> GetAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct = default) =>
        GetRowAsync(connection, profileId, type, itemId, ct);

    public static async Task ClearAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM playback_progress WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId")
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
            .Command("DELETE FROM playback_progress WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId AND updatedAt <= $at")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId)
            .Bind("$at", at);
        return await command.ExecuteCountAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Every episode resume position for one series — "Remove from history" on a show runs this too.</summary>
    public static async Task ClearSeriesEpisodesAsync(SqliteConnection connection, long profileId, long seriesId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                DELETE FROM playback_progress WHERE profileId = $profileId AND mediaType = 'EPISODE'
                AND itemId IN (SELECT id FROM episodes WHERE seriesId = $seriesId)
                """)
            .Bind("$profileId", profileId)
            .Bind("$seriesId", seriesId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task ClearProfileAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM playback_progress WHERE profileId = $profileId")
            .Bind("$profileId", profileId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task ClearProfileTypeAsync(SqliteConnection connection, long profileId, MediaType type, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM playback_progress WHERE profileId = $profileId AND mediaType = $type")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>One profile's resume positions, so a "clear" can record each deletion before it happens.</summary>
    public static async Task<List<PlaybackProgressEntity>> GetForProfileAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM playback_progress WHERE profileId = $profileId")
            .Bind("$profileId", profileId);
        return await ReadListAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<PlaybackProgressEntity>> GetForProfileTypeAsync(SqliteConnection connection, long profileId, MediaType type, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM playback_progress WHERE profileId = $profileId AND mediaType = $type")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type));
        return await ReadListAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>The episodes of one series that have a resume position — the ids whose removal is recorded.</summary>
    public static async Task<List<long>> EpisodeIdsWithProgressAsync(SqliteConnection connection, long profileId, long seriesId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                SELECT itemId FROM playback_progress WHERE profileId = $profileId AND mediaType = 'EPISODE'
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
    public static async Task<List<PlaybackProgressEntity>> GetAllOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM playback_progress");
        return await ReadListAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>User-data rows tied to one source, already joined to stable content keys.</summary>
    public static async Task<List<UserDataExportRow>> ExportRowsForSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                SELECT p.profileId AS profileId, p.mediaType AS mediaType, p.itemId AS itemId,
                    COALESCE(c.sourceId, m.sourceId, s.sourceId, episodeSeries.sourceId) AS sourceId,
                    COALESCE(c.remoteId, m.remoteId, s.remoteId, e.remoteId) AS remoteId,
                    COALESCE(c.name, m.name, s.name) AS name,
                    episodeSeries.remoteId AS seriesRemoteId, episodeSeries.name AS seriesName,
                    e.seasonNumber AS seasonNumber, e.episodeNumber AS episodeNumber,
                    p.updatedAt AS at, p.positionMs AS positionMs, p.durationMs AS durationMs
                FROM playback_progress p
                LEFT JOIN channels c ON p.mediaType = 'LIVE' AND p.itemId = c.id
                LEFT JOIN movies m ON p.mediaType = 'MOVIE' AND p.itemId = m.id
                LEFT JOIN series s ON p.mediaType = 'SERIES' AND p.itemId = s.id
                LEFT JOIN episodes e ON p.mediaType = 'EPISODE' AND p.itemId = e.id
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
                DELETE FROM playback_progress WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId AND (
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

    /// <summary>
    /// The episode most recently watched in <c>seriesId</c> (by this profile), or null — so opening a show
    /// can jump straight to where you left off instead of episode 1.
    /// </summary>
    public static async Task<long?> LastWatchedEpisodeIdAsync(SqliteConnection connection, long profileId, long seriesId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                SELECT itemId FROM playback_progress
                WHERE profileId = $profileId AND mediaType = 'EPISODE'
                AND itemId IN (SELECT id FROM episodes WHERE seriesId = $seriesId)
                ORDER BY updatedAt DESC LIMIT 1
                """)
            .Bind("$profileId", profileId)
            .Bind("$seriesId", seriesId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetNullableInt64(0) : null;
    }

    /// <summary>All episode resume positions for one series (this profile) — the Series screen's indicators.</summary>
    public static async Task<List<PlaybackProgressEntity>> ObserveSeriesEpisodeProgressAsync(SqliteConnection connection, long profileId, long seriesId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                SELECT * FROM playback_progress WHERE profileId = $profileId AND mediaType = 'EPISODE'
                AND itemId IN (SELECT id FROM episodes WHERE seriesId = $seriesId)
                """)
            .Bind("$profileId", profileId)
            .Bind("$seriesId", seriesId);
        return await ReadListAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>All movie resume positions for this profile — the Movies grid's watched/in-progress indicators.</summary>
    public static async Task<List<PlaybackProgressEntity>> ObserveMovieProgressAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM playback_progress WHERE profileId = $profileId AND mediaType = 'MOVIE'")
            .Bind("$profileId", profileId);
        return await ReadListAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Per series, the resume position of the episode this profile watched most recently — the progress
    /// bar on a show's poster. SQLite takes the bare columns from the row holding <c>MAX(updatedAt)</c>.
    /// </summary>
    public static async Task<List<SeriesProgressRow>> ObserveLatestEpisodeProgressPerSeriesAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                SELECT e.seriesId AS seriesId, p.positionMs AS positionMs, p.durationMs AS durationMs,
                    MAX(p.updatedAt) AS updatedAt
                FROM playback_progress p JOIN episodes e ON e.id = p.itemId
                WHERE p.profileId = $profileId AND p.mediaType = 'EPISODE' GROUP BY e.seriesId
                """)
            .Bind("$profileId", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SeriesProgressRow>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new SeriesProgressRow(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt64(3)));
        }

        return rows;
    }

    /// <summary>
    /// Drops resume positions orphaned by a re-sync (see FavoriteDao.purgeOrphans). Episodes are excluded —
    /// they load lazily, so episode progress is kept and re-attached when the show opens.
    /// </summary>
    public static async Task PurgeOrphansAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command(
            """
            DELETE FROM playback_progress WHERE
            (mediaType = 'LIVE'   AND itemId NOT IN (SELECT id FROM channels)) OR
            (mediaType = 'MOVIE'  AND itemId NOT IN (SELECT id FROM movies))   OR
            (mediaType = 'SERIES' AND itemId NOT IN (SELECT id FROM series))
            """);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Shared by <see cref="ObserveAsync"/> and <see cref="GetAsync"/>, which run the same query.</summary>
    private static async Task<PlaybackProgressEntity?> GetRowAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct)
    {
        await using var command = connection
            .Command("SELECT * FROM playback_progress WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapPlaybackProgress(reader) : null;
    }

    private static async Task<List<PlaybackProgressEntity>> ReadListAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<PlaybackProgressEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapPlaybackProgress(reader));
        }

        return rows;
    }
}

/// <summary>One row of <see cref="ProgressDao.ObserveLatestEpisodeProgressPerSeriesAsync"/>.</summary>
public sealed record SeriesProgressRow(long SeriesId, long PositionMs, long DurationMs, long UpdatedAt);
