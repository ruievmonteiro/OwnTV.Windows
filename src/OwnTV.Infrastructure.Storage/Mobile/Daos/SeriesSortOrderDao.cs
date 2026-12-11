using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>SeriesSortOrderDao</c>. Flow-returning Room methods are exposed as snapshot reads here: WPF
/// has no Room <c>Flow</c>, so observing is a consumer concern and the SQL/projection stays identical.
/// </summary>
public static class SeriesSortOrderDao
{
    private const string Columns = "`id`, `profileId`, `seriesId`, `seasonsDescending`, `episodesDescending`";

    /// <summary>The one row for a series, or null when the user has never changed it.</summary>
    public static async Task<SeriesSortOrderEntity?> ObserveAsync(SqliteConnection connection, long profileId, long seriesId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM series_sort_order WHERE profileId = $profileId AND seriesId = $seriesId")
            .Bind("$profileId", profileId)
            .Bind("$seriesId", seriesId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapSeriesSortOrder(reader) : null;
    }

    public static async Task<List<long>> InsertAllAsync(SqliteConnection connection, IReadOnlyList<SeriesSortOrderEntity> rows, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var ids = new List<long>(rows.Count);
        foreach (var row in rows)
        {
            ArgumentNullException.ThrowIfNull(row);
            await using var command = connection
                .Command($"INSERT OR REPLACE INTO series_sort_order ({Columns}) VALUES ($id, $profileId, $seriesId, $seasonsDescending, $episodesDescending)")
                .Bind("$id", row.Id == 0 ? null : row.Id)
                .Bind("$profileId", row.ProfileId)
                .Bind("$seriesId", row.SeriesId)
                .Bind("$seasonsDescending", row.SeasonsDescending)
                .Bind("$episodesDescending", row.EpisodesDescending);
            ids.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return ids;
    }

    /// <summary>The row id for a series, or null when the user has never changed it.</summary>
    public static async Task<long?> FindRowIdAsync(SqliteConnection connection, long profileId, long seriesId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT id FROM series_sort_order WHERE profileId = $profileId AND seriesId = $seriesId LIMIT 1")
            .Bind("$profileId", profileId)
            .Bind("$seriesId", seriesId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetNullableInt64(0) : null;
    }

    /// <summary>
    /// Sets both orders in one write, keeping the existing row's id via SQLite's UPSERT on the unique
    /// (profileId, seriesId) index.
    /// </summary>
    public static async Task SetOrderAsync(SqliteConnection connection, long profileId, long seriesId, bool seasonsDescending, bool episodesDescending, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                INSERT INTO series_sort_order (profileId, seriesId, seasonsDescending, episodesDescending)
                VALUES ($profileId, $seriesId, $seasonsDescending, $episodesDescending)
                ON CONFLICT(profileId, seriesId) DO UPDATE SET
                seasonsDescending = $seasonsDescending, episodesDescending = $episodesDescending
                """)
            .Bind("$profileId", profileId)
            .Bind("$seriesId", seriesId)
            .Bind("$seasonsDescending", seasonsDescending)
            .Bind("$episodesDescending", episodesDescending);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Everything, for Backup &amp; Restore / re-sync snapshotting.</summary>
    public static async Task<List<SeriesSortOrderEntity>> GetAllOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM series_sort_order");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SeriesSortOrderEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapSeriesSortOrder(reader));
        }

        return rows;
    }

    /// <summary>Sort rows for one source joined to their series' stable identity — the per-source re-sync snapshot.</summary>
    public static async Task<List<SeriesSortOrderExportRow>> ExportRowsForSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                SELECT o.profileId AS profileId, o.seriesId AS seriesId,
                    o.seasonsDescending AS seasonsDescending, o.episodesDescending AS episodesDescending,
                    s.sourceId AS sourceId, s.remoteId AS remoteId, s.name AS name
                FROM series_sort_order o JOIN series s ON o.seriesId = s.id WHERE s.sourceId = $sourceId
                """)
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SeriesSortOrderExportRow>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new SeriesSortOrderExportRow(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetBoolean(2),
                reader.GetBoolean(3),
                reader.GetInt64(4),
                reader.GetNullableString(5),
                reader.GetNullableString(6)));
        }

        return rows;
    }

    /// <summary>Snapshot-scoped orphan drop, mirroring FavoriteDao.purgeSnapshotOrphan.</summary>
    public static async Task PurgeSnapshotOrphanAsync(SqliteConnection connection, long profileId, long seriesId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                DELETE FROM series_sort_order WHERE profileId = $profileId AND seriesId = $seriesId
                AND seriesId NOT IN (SELECT id FROM series)
                """)
            .Bind("$profileId", profileId)
            .Bind("$seriesId", seriesId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Drops rows whose series no longer exists, after a re-sync relink.</summary>
    public static async Task PurgeOrphansAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("DELETE FROM series_sort_order WHERE seriesId NOT IN (SELECT id FROM series)");
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// One sort row joined to its series' stable identity (Mobile's <c>SeriesSortOrderExportRow</c>); there is
/// no mediaType because these rows only ever cover series.
/// </summary>
public sealed record SeriesSortOrderExportRow(
    long ProfileId,
    long SeriesId,
    bool SeasonsDescending,
    bool EpisodesDescending,
    long SourceId,
    string? RemoteId,
    string? Name);
