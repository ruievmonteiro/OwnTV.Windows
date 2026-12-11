using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>FavoriteDao</c>. Flow-returning Room methods are exposed as snapshot reads here: WPF has
/// no Room <c>Flow</c>, so observing is a consumer concern and the SQL/projection stays identical.
/// </summary>
public static class FavoriteDao
{
    private const string Columns = "`id`, `profileId`, `mediaType`, `itemId`, `addedAt`";

    public static async Task AddAsync(SqliteConnection connection, FavoriteEntity favorite, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(favorite);
        // Room's add() returns Unit, so the rowid is only computed, never surfaced.
        await using var command = connection
            .Command($"INSERT OR IGNORE INTO favorites ({Columns}) VALUES ($id, $profileId, $mediaType, $itemId, $addedAt)")
            .Bind("$id", favorite.Id == 0 ? null : favorite.Id)
            .Bind("$profileId", favorite.ProfileId)
            .Bind("$mediaType", MobileConverters.ToDb(favorite.MediaType))
            .Bind("$itemId", favorite.ItemId)
            .Bind("$addedAt", favorite.AddedAt);
        await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task RemoveAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM favorites WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Every favorite of one profile: a restore's Replace, before the backup's are put back.</summary>
    public static async Task ClearProfileAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM favorites WHERE profileId = $profileId")
            .Bind("$profileId", profileId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes the row only when it is older than <c>at</c> — the local-sync merge rule for an incoming
    /// deletion. Returns the number of rows removed.
    /// </summary>
    public static async Task<int> RemoveIfOlderThanAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, long at, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM favorites WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId AND addedAt <= $at")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId)
            .Bind("$at", at);
        return await command.ExecuteCountAsync(ct).ConfigureAwait(false);
    }

    public static Task<bool> IsFavoriteAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct = default) =>
        HasRowAsync(connection, profileId, type, itemId, ct);

    /// <summary>When it was favorited — the dry run compares it against an incoming deletion.</summary>
    public static async Task<long?> AddedAtAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT addedAt FROM favorites WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetNullableInt64(0) : null;
    }

    /// <summary>Does this row already exist? The dry run before a sync counts what is genuinely new.</summary>
    public static Task<bool> ExistsAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct = default) =>
        HasRowAsync(connection, profileId, type, itemId, ct);

    public static async Task<int> CountAsync(SqliteConnection connection, long profileId, MediaType type, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT COUNT(*) FROM favorites WHERE profileId = $profileId AND mediaType = $type")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    /// <summary>Favorite item ids for a type, so lists can mark rows without a per-row query.</summary>
    public static async Task<List<long>> ObserveFavoriteIdsAsync(SqliteConnection connection, long profileId, MediaType type, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT itemId FROM favorites WHERE profileId = $profileId AND mediaType = $type")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<long>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetInt64(0));
        }

        return rows;
    }

    /// <summary>Everything, for Backup &amp; Restore.</summary>
    public static async Task<List<FavoriteEntity>> GetAllOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM favorites");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<FavoriteEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapFavorite(reader));
        }

        return rows;
    }

    /// <summary>User-data rows tied to one source, already joined to stable content keys.</summary>
    public static async Task<List<UserDataExportRow>> ExportRowsForSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                SELECT f.profileId AS profileId, f.mediaType AS mediaType, f.itemId AS itemId,
                    COALESCE(c.sourceId, m.sourceId, s.sourceId, episodeSeries.sourceId) AS sourceId,
                    COALESCE(c.remoteId, m.remoteId, s.remoteId, e.remoteId) AS remoteId,
                    COALESCE(c.name, m.name, s.name) AS name,
                    episodeSeries.remoteId AS seriesRemoteId, episodeSeries.name AS seriesName,
                    e.seasonNumber AS seasonNumber, e.episodeNumber AS episodeNumber,
                    f.addedAt AS at, 0 AS positionMs, 0 AS durationMs
                FROM favorites f
                LEFT JOIN channels c ON f.mediaType = 'LIVE' AND f.itemId = c.id
                LEFT JOIN movies m ON f.mediaType = 'MOVIE' AND f.itemId = m.id
                LEFT JOIN series s ON f.mediaType = 'SERIES' AND f.itemId = s.id
                LEFT JOIN episodes e ON f.mediaType = 'EPISODE' AND f.itemId = e.id
                LEFT JOIN series episodeSeries ON e.seriesId = episodeSeries.id
                WHERE c.sourceId = $sourceId OR m.sourceId = $sourceId OR s.sourceId = $sourceId OR episodeSeries.sourceId = $sourceId
                """)
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<UserDataExportRow>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MapUserDataExportRow(reader));
        }

        return rows;
    }

    public static async Task PurgeSnapshotOrphanAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                DELETE FROM favorites WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId AND (
                ($type = 'LIVE'   AND itemId NOT IN (SELECT id FROM channels)) OR
                ($type = 'MOVIE'  AND itemId NOT IN (SELECT id FROM movies))   OR
                ($type = 'SERIES' AND itemId NOT IN (SELECT id FROM series))
                )
                """)
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops favorites whose content row no longer exists — content is clear-then-insert on every sync,
    /// so a favorite's itemId goes stale. Episodes are excluded (they load lazily).
    /// </summary>
    public static async Task PurgeOrphansAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command(
            """
            DELETE FROM favorites WHERE
            (mediaType = 'LIVE'   AND itemId NOT IN (SELECT id FROM channels)) OR
            (mediaType = 'MOVIE'  AND itemId NOT IN (SELECT id FROM movies))   OR
            (mediaType = 'SERIES' AND itemId NOT IN (SELECT id FROM series))
            """);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Shared by <see cref="IsFavoriteAsync"/> and <see cref="ExistsAsync"/>.</summary>
    private static async Task<bool> HasRowAsync(SqliteConnection connection, long profileId, MediaType type, long itemId, CancellationToken ct)
    {
        await using var command = connection
            .Command("SELECT EXISTS(SELECT 1 FROM favorites WHERE profileId = $profileId AND mediaType = $type AND itemId = $itemId)")
            .Bind("$profileId", profileId)
            .Bind("$type", MobileConverters.ToDb(type))
            .Bind("$itemId", itemId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) && reader.GetInt64(0) != 0;
    }

    /// <summary>
    /// Maps the projection of <see cref="ExportRowsForSourceAsync"/> — shared with <c>HistoryDao</c> and
    /// <c>ProgressDao</c>, whose export queries select the same thirteen columns in the same order.
    /// </summary>
    internal static UserDataExportRow MapUserDataExportRow(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        MobileConverters.MediaTypeFromDb(reader.GetString(1)),
        reader.GetInt64(2),
        reader.GetInt64(3),
        reader.GetNullableString(4),
        reader.GetNullableString(5),
        reader.GetNullableString(6),
        reader.GetNullableString(7),
        reader.GetNullableInt32(8),
        reader.GetNullableInt32(9),
        reader.GetInt64(10),
        reader.GetInt64(11),
        reader.GetInt64(12));
}

/// <summary>
/// One user-data row joined to its content's stable identity (Mobile's <c>UserDataExportRow</c>), used
/// by <see cref="FavoriteDao"/>, <see cref="HistoryDao"/> and <see cref="ProgressDao"/>.
/// </summary>
public sealed record UserDataExportRow(
    long ProfileId,
    MediaType MediaType,
    long ItemId,
    long SourceId,
    string? RemoteId,
    string? Name,
    string? SeriesRemoteId,
    string? SeriesName,
    int? SeasonNumber,
    int? EpisodeNumber,
    long At,
    long PositionMs,
    long DurationMs);
