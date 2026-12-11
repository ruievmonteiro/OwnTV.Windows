using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>TombstoneDao</c>: deleted-user-data markers written when the user removes a favorite, a
/// history entry, a resume position or a custom-category membership, read by local sync so the deletion
/// travels to the other device instead of being undone by it.
/// </summary>
public static class TombstoneDao
{
    /// <summary>
    /// Records a deletion, keeping the LATER moment when one is already there: an older tombstone loses to
    /// a re-add that happened in between.
    /// </summary>
    public static async Task RecordAsync(SqliteConnection connection, long profileId, string kind, string identity, long deletedAt, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                INSERT INTO user_data_tombstones (profileId, kind, identity, deletedAt) VALUES ($profileId, $kind, $identity, $deletedAt)
                ON CONFLICT(profileId, kind, identity) DO UPDATE SET deletedAt = MAX(deletedAt, $deletedAt)
                """)
            .Bind("$profileId", profileId)
            .Bind("$kind", kind)
            .Bind("$identity", identity)
            .Bind("$deletedAt", deletedAt);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>When this row was deleted, or null if it never was. Gates a merge insert of the same record.</summary>
    public static async Task<long?> DeletedAtAsync(SqliteConnection connection, long profileId, string kind, string identity, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT deletedAt FROM user_data_tombstones WHERE profileId = $profileId AND kind = $kind AND identity = $identity")
            .Bind("$profileId", profileId)
            .Bind("$kind", kind)
            .Bind("$identity", identity);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetNullableInt64(0) : null;
    }

    /// <summary>Everything, for the sync payload.</summary>
    public static async Task<List<UserDataTombstoneEntity>> GetAllOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM user_data_tombstones");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<UserDataTombstoneEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapTombstone(reader));
        }

        return rows;
    }

    public static async Task<int> CountAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT COUNT(*) FROM user_data_tombstones");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    /// <summary>
    /// Forgets this device's deletions for <c>profileIds</c> — what a *restore* does before applying a
    /// file, and only a restore. A merge must NOT call this.
    /// </summary>
    public static async Task DeleteForProfilesAsync(SqliteConnection connection, IReadOnlyList<long> profileIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profileIds);
        var sql = $"DELETE FROM user_data_tombstones WHERE profileId IN ({MobileSql.InList("profileIds", profileIds.Count)})";
        await using var command = connection
            .Command(sql)
            .BindList("profileIds", profileIds);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Drops all but the <c>keep</c> newest — a tombstone is only useful until every device has seen it.</summary>
    public static async Task PruneAsync(SqliteConnection connection, int keep, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                """
                DELETE FROM user_data_tombstones WHERE id NOT IN
                (SELECT id FROM user_data_tombstones ORDER BY deletedAt DESC LIMIT $keep)
                """)
            .Bind("$keep", keep);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
