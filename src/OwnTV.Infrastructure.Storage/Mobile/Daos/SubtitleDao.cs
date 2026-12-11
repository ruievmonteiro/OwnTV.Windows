using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>A cached subtitle joined with the content it is linked to — restore-on-replay and delete lists.</summary>
public sealed record LinkedSubtitle(
    long CacheId,
    string ContentKey,
    string ContentTitle,
    string MediaType,
    string? Language,
    string? LanguageName,
    string? ReleaseName,
    string? Format,
    string FileName,
    string CachedPath,
    long? OpenSubFileId,
    long AddedAt);

/// <summary>
/// Mobile <c>SubtitleDao</c>: data access for the external-subtitle tables. No Room <c>Flow</c>
/// observers exist in the original, so every method here is a plain snapshot read or write.
/// </summary>
public static class SubtitleDao
{
    private const string CacheColumns =
        "`id`, `source`, `openSubFileId`, `language`, `languageName`, `releaseName`, `format`, " +
        "`hearingImpaired`, `fileName`, `cachedPath`, `lastUsedAt`";

    private const string SelectionColumns =
        "`profileId`, `contentKey`, `cacheId`, `off`, `updatedAt`";

    private const string TimingColumns =
        "`profileId`, `contentKey`, `subtitleKey`, `offsetMs`, `updatedAt`";

    private const string LinkColumns =
        "`profileId`, `contentKey`, `cacheId`, `mediaType`, `contentTitle`, `addedAt`";

    /// <summary>The joined projection both <c>linksForContent</c> and <c>linksForType</c> return.</summary>
    private const string LinkedColumns =
        "c.id AS cacheId, l.contentKey AS contentKey, l.contentTitle AS contentTitle, " +
        "l.mediaType AS mediaType, c.language AS language, c.languageName AS languageName, " +
        "c.releaseName AS releaseName, c.format AS format, c.fileName AS fileName, " +
        "c.cachedPath AS cachedPath, c.openSubFileId AS openSubFileId, l.addedAt AS addedAt";

    public static async Task<long> InsertCacheAsync(
        SqliteConnection connection,
        SubtitleCacheEntity entry,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO subtitle_cache ({CacheColumns}) VALUES ($id, $source, $openSubFileId, $language, $languageName, $releaseName, $format, $hearingImpaired, $fileName, $cachedPath, $lastUsedAt)")
            .Bind("$id", entry.Id == 0 ? null : entry.Id)
            .Bind("$source", entry.Source)
            .Bind("$openSubFileId", entry.OpenSubFileId)
            .Bind("$language", entry.Language)
            .Bind("$languageName", entry.LanguageName)
            .Bind("$releaseName", entry.ReleaseName)
            .Bind("$format", entry.Format)
            .Bind("$hearingImpaired", entry.HearingImpaired)
            .Bind("$fileName", entry.FileName)
            .Bind("$cachedPath", entry.CachedPath)
            .Bind("$lastUsedAt", entry.LastUsedAt);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task<SubtitleCacheEntity?> FindByOpenSubFileIdAsync(
        SqliteConnection connection,
        long fileId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM subtitle_cache WHERE openSubFileId = $fileId LIMIT 1")
            .Bind("$fileId", fileId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapSubtitleCache(reader) : null;
    }

    public static async Task<SubtitleCacheEntity?> CacheByIdAsync(SqliteConnection connection, long id, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM subtitle_cache WHERE id = $id LIMIT 1")
            .Bind("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapSubtitleCache(reader) : null;
    }

    public static async Task<SubtitleCacheEntity?> FindLocalByFileNameAsync(
        SqliteConnection connection,
        string fileName,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM subtitle_cache WHERE source = 'LOCAL' AND fileName = $fileName LIMIT 1")
            .Bind("$fileName", fileName);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapSubtitleCache(reader) : null;
    }

    public static async Task<List<SubtitleCacheEntity>> LocalsByFileNameAsync(
        SqliteConnection connection,
        string fileName,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM subtitle_cache WHERE source = 'LOCAL' AND fileName = $fileName")
            .Bind("$fileName", fileName);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SubtitleCacheEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapSubtitleCache(reader));
        }

        return rows;
    }

    public static async Task TouchCacheAsync(SqliteConnection connection, long id, long now, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE subtitle_cache SET lastUsedAt = $now WHERE id = $id")
            .Bind("$now", now)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task DeleteCacheAsync(SqliteConnection connection, long id, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM subtitle_cache WHERE id = $id")
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<long> UpsertSelectionAsync(
        SqliteConnection connection,
        SubtitleSelectionEntity selection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO subtitle_selection ({SelectionColumns}) VALUES ($profileId, $contentKey, $cacheId, $off, $updatedAt)")
            .Bind("$profileId", selection.ProfileId)
            .Bind("$contentKey", selection.ContentKey)
            .Bind("$cacheId", selection.CacheId)
            .Bind("$off", selection.Off)
            .Bind("$updatedAt", selection.UpdatedAt);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task<SubtitleSelectionEntity?> SelectionAsync(
        SqliteConnection connection,
        long profileId,
        string contentKey,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM subtitle_selection WHERE profileId = $profileId AND contentKey = $contentKey LIMIT 1")
            .Bind("$profileId", profileId)
            .Bind("$contentKey", contentKey);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapSubtitleSelection(reader) : null;
    }

    public static async Task<long> UpsertTimingAsync(
        SqliteConnection connection,
        SubtitleTimingEntity timing,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(timing);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO subtitle_timing ({TimingColumns}) VALUES ($profileId, $contentKey, $subtitleKey, $offsetMs, $updatedAt)")
            .Bind("$profileId", timing.ProfileId)
            .Bind("$contentKey", timing.ContentKey)
            .Bind("$subtitleKey", timing.SubtitleKey)
            .Bind("$offsetMs", timing.OffsetMs)
            .Bind("$updatedAt", timing.UpdatedAt);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task<int?> TimingOffsetAsync(
        SqliteConnection connection,
        long profileId,
        string contentKey,
        string subtitleKey,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT offsetMs FROM subtitle_timing WHERE profileId = $profileId AND contentKey = $contentKey AND subtitleKey = $subtitleKey LIMIT 1")
            .Bind("$profileId", profileId)
            .Bind("$contentKey", contentKey)
            .Bind("$subtitleKey", subtitleKey);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetNullableInt32(0) : null;
    }

    public static async Task<long> InsertLinkAsync(SqliteConnection connection, SubtitleLinkEntity link, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO subtitle_link ({LinkColumns}) VALUES ($profileId, $contentKey, $cacheId, $mediaType, $contentTitle, $addedAt)")
            .Bind("$profileId", link.ProfileId)
            .Bind("$contentKey", link.ContentKey)
            .Bind("$cacheId", link.CacheId)
            .Bind("$mediaType", link.MediaType)
            .Bind("$contentTitle", link.ContentTitle)
            .Bind("$addedAt", link.AddedAt);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    /// <summary>All subtitles a profile downloaded for one movie/episode.</summary>
    public static async Task<List<LinkedSubtitle>> LinksForContentAsync(
        SqliteConnection connection,
        long profileId,
        string contentKey,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT {LinkedColumns} FROM subtitle_link l JOIN subtitle_cache c ON c.id = l.cacheId WHERE l.profileId = $profileId AND l.contentKey = $contentKey ORDER BY l.addedAt DESC")
            .Bind("$profileId", profileId)
            .Bind("$contentKey", contentKey);
        return await ReadLinkedSubtitlesAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>All subtitles a profile downloaded for a media type.</summary>
    public static async Task<List<LinkedSubtitle>> LinksForTypeAsync(
        SqliteConnection connection,
        long profileId,
        string mediaType,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT {LinkedColumns} FROM subtitle_link l JOIN subtitle_cache c ON c.id = l.cacheId WHERE l.profileId = $profileId AND l.mediaType = $mediaType ORDER BY l.contentTitle, c.languageName")
            .Bind("$profileId", profileId)
            .Bind("$mediaType", mediaType);
        return await ReadLinkedSubtitlesAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<int> LinkCountForCacheOtherProfilesAsync(
        SqliteConnection connection,
        long cacheId,
        long profileId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT COUNT(*) FROM subtitle_link WHERE cacheId = $cacheId AND profileId != $profileId")
            .Bind("$cacheId", cacheId)
            .Bind("$profileId", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    public static async Task DeleteLinksForProfileAsync(
        SqliteConnection connection,
        long profileId,
        long cacheId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM subtitle_link WHERE profileId = $profileId AND cacheId = $cacheId")
            .Bind("$profileId", profileId)
            .Bind("$cacheId", cacheId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task ClearSelectionsForCacheAsync(
        SqliteConnection connection,
        long profileId,
        long cacheId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE subtitle_selection SET cacheId = NULL WHERE profileId = $profileId AND cacheId = $cacheId")
            .Bind("$profileId", profileId)
            .Bind("$cacheId", cacheId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<List<long>> CacheIdsForTypeAsync(
        SqliteConnection connection,
        long profileId,
        string mediaType,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT DISTINCT cacheId FROM subtitle_link WHERE profileId = $profileId AND mediaType = $mediaType")
            .Bind("$profileId", profileId)
            .Bind("$mediaType", mediaType);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<long>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetInt64(0));
        }

        return rows;
    }

    public static async Task DeleteLinksForProfileAndTypeAsync(
        SqliteConnection connection,
        long profileId,
        long cacheId,
        string mediaType,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM subtitle_link WHERE profileId = $profileId AND cacheId = $cacheId AND mediaType = $mediaType")
            .Bind("$profileId", profileId)
            .Bind("$cacheId", cacheId)
            .Bind("$mediaType", mediaType);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<int> LinkCountForCacheAsync(
        SqliteConnection connection,
        long cacheId,
        long profileId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT COUNT(*) FROM subtitle_link WHERE cacheId = $cacheId AND profileId = $profileId")
            .Bind("$cacheId", cacheId)
            .Bind("$profileId", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    public static async Task<List<SubtitleCacheEntity>> AllCacheOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM subtitle_cache");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SubtitleCacheEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapSubtitleCache(reader));
        }

        return rows;
    }

    public static async Task<List<SubtitleSelectionEntity>> AllSelectionsOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM subtitle_selection");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SubtitleSelectionEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapSubtitleSelection(reader));
        }

        return rows;
    }

    public static async Task<List<SubtitleTimingEntity>> AllTimingsOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM subtitle_timing");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SubtitleTimingEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapSubtitleTiming(reader));
        }

        return rows;
    }

    public static async Task<List<SubtitleLinkEntity>> AllLinksOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM subtitle_link");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SubtitleLinkEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapSubtitleLink(reader));
        }

        return rows;
    }

    /// <summary>Reads the joined projection by explicit ordinals, in SELECT-list order.</summary>
    private static async Task<List<LinkedSubtitle>> ReadLinkedSubtitlesAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<LinkedSubtitle>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new LinkedSubtitle(
                CacheId: reader.GetInt64(0),
                ContentKey: reader.GetString(1),
                ContentTitle: reader.GetString(2),
                MediaType: reader.GetString(3),
                Language: reader.GetNullableString(4),
                LanguageName: reader.GetNullableString(5),
                ReleaseName: reader.GetNullableString(6),
                Format: reader.GetNullableString(7),
                FileName: reader.GetString(8),
                CachedPath: reader.GetString(9),
                OpenSubFileId: reader.GetNullableInt64(10),
                AddedAt: reader.GetInt64(11)));
        }

        return rows;
    }
}
