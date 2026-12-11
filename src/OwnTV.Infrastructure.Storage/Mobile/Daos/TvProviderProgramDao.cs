using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>TvProviderProgramDao</c>: the rows mirrored into an Android TV provider surface. No Room
/// <c>Flow</c> observers exist in the original, so every method here is a plain snapshot read/write.
/// </summary>
public static class TvProviderProgramDao
{
    private const string Columns =
        "`id`, `profileId`, `surface`, `mediaType`, `groupId`, `targetItemId`, `providerProgramId`, " +
        "`lastPositionMs`, `durationMs`, `lastEngagementAt`, `lastPublishedAt`";

    public static async Task<long> UpsertAsync(
        SqliteConnection connection,
        TvProviderProgramEntity row,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(row);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO tv_provider_programs ({Columns}) VALUES ($id, $profileId, $surface, $mediaType, $groupId, $targetItemId, $providerProgramId, $lastPositionMs, $durationMs, $lastEngagementAt, $lastPublishedAt)")
            .Bind("$id", row.Id == 0 ? null : row.Id)
            .Bind("$profileId", row.ProfileId)
            .Bind("$surface", MobileConverters.ToDb(row.Surface))
            .Bind("$mediaType", MobileConverters.ToDb(row.MediaType))
            .Bind("$groupId", row.GroupId)
            .Bind("$targetItemId", row.TargetItemId)
            .Bind("$providerProgramId", row.ProviderProgramId)
            .Bind("$lastPositionMs", row.LastPositionMs)
            .Bind("$durationMs", row.DurationMs)
            .Bind("$lastEngagementAt", row.LastEngagementAt)
            .Bind("$lastPublishedAt", row.LastPublishedAt);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task<List<long>> UpsertAllAsync(
        SqliteConnection connection,
        IReadOnlyList<TvProviderProgramEntity> rows,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var ids = new List<long>(rows.Count);
        foreach (var row in rows)
        {
            ids.Add(await UpsertAsync(connection, row, ct).ConfigureAwait(false));
        }

        return ids;
    }

    public static async Task<TvProviderProgramEntity?> FindAsync(
        SqliteConnection connection,
        long profileId,
        TvProviderSurface surface,
        MediaType mediaType,
        long groupId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM tv_provider_programs WHERE profileId = $profileId AND surface = $surface AND mediaType = $mediaType AND groupId = $groupId LIMIT 1")
            .Bind("$profileId", profileId)
            .Bind("$surface", MobileConverters.ToDb(surface))
            .Bind("$mediaType", MobileConverters.ToDb(mediaType))
            .Bind("$groupId", groupId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapTvProviderProgram(reader) : null;
    }

    public static async Task<List<TvProviderProgramEntity>> GetAllForProfileAsync(
        SqliteConnection connection,
        long profileId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM tv_provider_programs WHERE profileId = $profileId ORDER BY surface ASC, lastPublishedAt DESC")
            .Bind("$profileId", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<TvProviderProgramEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapTvProviderProgram(reader));
        }

        return rows;
    }

    public static async Task<List<TvProviderProgramEntity>> GetForSurfaceAsync(
        SqliteConnection connection,
        long profileId,
        TvProviderSurface surface,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM tv_provider_programs WHERE profileId = $profileId AND surface = $surface")
            .Bind("$profileId", profileId)
            .Bind("$surface", MobileConverters.ToDb(surface));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<TvProviderProgramEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapTvProviderProgram(reader));
        }

        return rows;
    }

    public static async Task DeleteAsync(
        SqliteConnection connection,
        long profileId,
        TvProviderSurface surface,
        MediaType mediaType,
        long groupId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM tv_provider_programs WHERE profileId = $profileId AND surface = $surface AND mediaType = $mediaType AND groupId = $groupId")
            .Bind("$profileId", profileId)
            .Bind("$surface", MobileConverters.ToDb(surface))
            .Bind("$mediaType", MobileConverters.ToDb(mediaType))
            .Bind("$groupId", groupId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task DeleteForProfileAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM tv_provider_programs WHERE profileId = $profileId")
            .Bind("$profileId", profileId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
