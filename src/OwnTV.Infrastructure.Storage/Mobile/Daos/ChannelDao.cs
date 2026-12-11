using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>A channel plus its category name, for richer global-search results ("category · #number").</summary>
public sealed record ChannelSearchResult(ChannelEntity Channel, string? CategoryName);

/// <summary>One channel's provider id and the guide key it is stored under — see <see cref="ChannelDao.GuideKeysForSourceAsync"/>.</summary>
public sealed record ChannelGuideKey(string RemoteId, string EpgChannelId);

/// <summary>A channel plus when it was last watched — for the Home screen's recent/continue rows.</summary>
public sealed record ChannelWithWatchedAt(ChannelEntity Channel, long WatchedAt);

/// <summary>A channel's playlist position and number — what numbering a playlist that has none needs.</summary>
public sealed record ChannelNumberProjection(long Id, string? RemoteId, int SortOrder, int? Number);

/// <summary>
/// Mobile <c>ChannelDao</c>. Flow-returning Room methods are snapshot reads here: WPF has no Room
/// <c>Flow</c>, so observing is a consumer concern and the SQL/projection stays identical. The same
/// applies to <c>PagingSource</c> methods, which return the whole bounded list as a snapshot.
/// </summary>
public static class ChannelDao
{
    /// <summary>
    /// Position applied to rows a range move has already shifted, so no range shifts a row twice.
    /// Real positions stay below half of it (a catalogue would need half a billion titles).
    /// </summary>
    private const int ParkedSortOrder = 1_000_000_000;

    private const string Columns =
        "`id`, `sourceId`, `categoryId`, `name`, `logoUrl`, `streamUrl`, `epgChannelId`, `number`, `remoteId`, " +
        "`sortOrder`, `catchup`, `catchupDays`, `catchupSource`, `catchupType`, `httpHeaders`, `drmConfig`, " +
        "`manifestType`, `directSource`, `contentHash`, `catchupCorrectionMin`, `providerName`, `nameKey`";

    private const string Values =
        "$id, $sourceId, $categoryId, $name, $logoUrl, $streamUrl, $epgChannelId, $number, $remoteId, " +
        "$sortOrder, $catchup, $catchupDays, $catchupSource, $catchupType, $httpHeaders, $drmConfig, " +
        "$manifestType, $directSource, $contentHash, $catchupCorrectionMin, $providerName, $nameKey";

    /// <summary>Batch insert; the sync layer calls this in chunks (~500) inside a transaction.</summary>
    public static async Task UpsertAllAsync(SqliteConnection connection, IReadOnlyList<ChannelEntity> channels, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        foreach (var channel in channels)
        {
            ArgumentNullException.ThrowIfNull(channel);
            await using var command = connection
                .Command($"INSERT OR REPLACE INTO channels ({Columns}) VALUES ({Values})")
                .Bind("$id", channel.Id == 0 ? null : channel.Id)
                .Bind("$sourceId", channel.SourceId)
                .Bind("$categoryId", channel.CategoryId)
                .Bind("$name", channel.Name)
                .Bind("$logoUrl", channel.LogoUrl)
                .Bind("$streamUrl", channel.StreamUrl)
                .Bind("$epgChannelId", channel.EpgChannelId)
                .Bind("$number", channel.Number)
                .Bind("$remoteId", channel.RemoteId)
                .Bind("$sortOrder", channel.SortOrder)
                .Bind("$catchup", channel.Catchup)
                .Bind("$catchupDays", channel.CatchupDays)
                .Bind("$catchupSource", channel.CatchupSource)
                .Bind("$catchupType", channel.CatchupType)
                .Bind("$httpHeaders", channel.HttpHeaders)
                .Bind("$drmConfig", channel.DrmConfig)
                .Bind("$manifestType", channel.ManifestType)
                .Bind("$directSource", channel.DirectSource)
                .Bind("$contentHash", channel.ContentHash)
                .Bind("$catchupCorrectionMin", channel.CatchupCorrectionMin)
                .Bind("$providerName", channel.ProviderName)
                .Bind("$nameKey", channel.NameKey);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public static async Task InsertAllAsync(SqliteConnection connection, IReadOnlyList<ChannelEntity> channels, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        foreach (var channel in channels)
        {
            ArgumentNullException.ThrowIfNull(channel);
            await using var command = connection
                .Command($"INSERT OR IGNORE INTO channels ({Columns}) VALUES ({Values})")
                .Bind("$id", channel.Id == 0 ? null : channel.Id)
                .Bind("$sourceId", channel.SourceId)
                .Bind("$categoryId", channel.CategoryId)
                .Bind("$name", channel.Name)
                .Bind("$logoUrl", channel.LogoUrl)
                .Bind("$streamUrl", channel.StreamUrl)
                .Bind("$epgChannelId", channel.EpgChannelId)
                .Bind("$number", channel.Number)
                .Bind("$remoteId", channel.RemoteId)
                .Bind("$sortOrder", channel.SortOrder)
                .Bind("$catchup", channel.Catchup)
                .Bind("$catchupDays", channel.CatchupDays)
                .Bind("$catchupSource", channel.CatchupSource)
                .Bind("$catchupType", channel.CatchupType)
                .Bind("$httpHeaders", channel.HttpHeaders)
                .Bind("$drmConfig", channel.DrmConfig)
                .Bind("$manifestType", channel.ManifestType)
                .Bind("$directSource", channel.DirectSource)
                .Bind("$contentHash", channel.ContentHash)
                .Bind("$catchupCorrectionMin", channel.CatchupCorrectionMin)
                .Bind("$providerName", channel.ProviderName)
                .Bind("$nameKey", channel.NameKey);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public static async Task UpdateAllAsync(SqliteConnection connection, IReadOnlyList<ChannelEntity> channels, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        foreach (var channel in channels)
        {
            ArgumentNullException.ThrowIfNull(channel);
            await using var command = connection
                .Command("""
                    UPDATE channels SET `sourceId` = $sourceId, `categoryId` = $categoryId, `name` = $name,
                        `logoUrl` = $logoUrl, `streamUrl` = $streamUrl, `epgChannelId` = $epgChannelId,
                        `number` = $number, `remoteId` = $remoteId, `sortOrder` = $sortOrder, `catchup` = $catchup,
                        `catchupDays` = $catchupDays, `catchupSource` = $catchupSource, `catchupType` = $catchupType,
                        `httpHeaders` = $httpHeaders, `drmConfig` = $drmConfig, `manifestType` = $manifestType,
                        `directSource` = $directSource, `contentHash` = $contentHash,
                        `catchupCorrectionMin` = $catchupCorrectionMin, `providerName` = $providerName,
                        `nameKey` = $nameKey
                    WHERE id = $id
                    """)
                .Bind("$sourceId", channel.SourceId)
                .Bind("$categoryId", channel.CategoryId)
                .Bind("$name", channel.Name)
                .Bind("$logoUrl", channel.LogoUrl)
                .Bind("$streamUrl", channel.StreamUrl)
                .Bind("$epgChannelId", channel.EpgChannelId)
                .Bind("$number", channel.Number)
                .Bind("$remoteId", channel.RemoteId)
                .Bind("$sortOrder", channel.SortOrder)
                .Bind("$catchup", channel.Catchup)
                .Bind("$catchupDays", channel.CatchupDays)
                .Bind("$catchupSource", channel.CatchupSource)
                .Bind("$catchupType", channel.CatchupType)
                .Bind("$httpHeaders", channel.HttpHeaders)
                .Bind("$drmConfig", channel.DrmConfig)
                .Bind("$manifestType", channel.ManifestType)
                .Bind("$directSource", channel.DirectSource)
                .Bind("$contentHash", channel.ContentHash)
                .Bind("$catchupCorrectionMin", channel.CatchupCorrectionMin)
                .Bind("$providerName", channel.ProviderName)
                .Bind("$nameKey", channel.NameKey)
                .Bind("$id", channel.Id);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public static async Task ClearSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM channels WHERE sourceId = $sourceId")
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>One-time cleanup of pre-stable-key M3U rows (remoteId was always NULL under clear-then-insert).</summary>
    public static async Task DeleteNullRemoteIdsAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM channels WHERE sourceId = $sourceId AND remoteId IS NULL")
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<ChannelEntity?> GetByIdAsync(SqliteConnection connection, long id, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM channels WHERE id = $id").Bind("$id", id);
        return await ReadFirstAsync(command, ct).ConfigureAwait(false);
    }

    // --- Stable-key lookups (Backup & Restore resolution: content ids change on re-sync) ---

    public static async Task<ChannelEntity?> FindByRemoteAsync(SqliteConnection connection, long sourceId, string remoteId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM channels WHERE sourceId = $sourceId AND remoteId = $remoteId LIMIT 1")
            .Bind("$sourceId", sourceId)
            .Bind("$remoteId", remoteId);
        return await ReadFirstAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Exact name, read through the <c>(sourceId, nameKey)</c> index.</summary>
    public static Task<ChannelEntity?> FindByNameAsync(SqliteConnection connection, long sourceId, string name, CancellationToken ct = default) =>
        FindByNameByKeyAsync(connection, sourceId, MobileText.NameKey(name), name, ct);

    public static async Task<ChannelEntity?> FindByNameByKeyAsync(SqliteConnection connection, long sourceId, string key, string name, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM channels WHERE sourceId = $sourceId AND nameKey = $key AND name = $name LIMIT 1")
            .Bind("$sourceId", sourceId)
            .Bind("$key", key)
            .Bind("$name", name);
        return await ReadFirstAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Channels whose own guide id is one of <paramref name="epgKeys"/> (normalised lower+trim) — Search's "On TV".</summary>
    public static async Task<List<ChannelEntity>> ByEpgKeysAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<string> epgKeys,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(epgKeys);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            $"AND LOWER(TRIM(epgChannelId)) IN ({MobileSql.InList("epgKeys", epgKeys.Count)})";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .BindList("epgKeys", epgKeys);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Channels a stored manual guide match may name, by its key's tail: the provider id, or the name.</summary>
    public static async Task<List<ChannelEntity>> ByRemoteIdsOrNamesAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<string> tails,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(tails);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            $"AND (remoteId IN ({MobileSql.InList("tails", tails.Count)}) OR name IN ({MobileSql.InList("tailNames", tails.Count)}))";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .BindList("tails", tails)
            .BindList("tailNames", tails);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Channels that carry an EPG id (so the guide grid only lists channels that can have a schedule).</summary>
    public static async Task<List<ChannelEntity>> ChannelsForGuideAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "AND epgChannelId IS NOT NULL AND epgChannelId != '' " +
            "ORDER BY number ASC, name ASC LIMIT $limit";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Every channel for these sources (incl. those with no/blank epg id) — drives bulk EPG auto-matching.</summary>
    public static async Task<List<ChannelEntity>> AllForSourcesAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "ORDER BY sourceId ASC, sortOrder ASC, name ASC LIMIT $limit";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Distinct normalised (lower+trim) tvg-ids across ALL channels — the set of EPG ids the user's
    /// channels actually reference, used to filter the bulk EPG sync down from the whole feed.
    /// </summary>
    public static async Task<List<string>> AllEpgChannelIdsAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command(
            "SELECT DISTINCT LOWER(TRIM(epgChannelId)) FROM channels WHERE epgChannelId IS NOT NULL AND epgChannelId != ''");
        return await ReadStringsAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Normalised tvg-ids of this source's channels that currently have <em>no</em> guide data at all.
    /// A catalog sync running after a guide sync leaves those channels' programmes missing until the
    /// user re-syncs EPG by hand; this finds exactly the channels in that hole.
    /// </summary>
    public static async Task<List<string>> EpgChannelIdsWithoutProgrammesAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT DISTINCT LOWER(TRIM(epgChannelId)) FROM channels " +
                "WHERE sourceId = $sourceId AND epgChannelId IS NOT NULL AND TRIM(epgChannelId) != '' " +
                "AND LOWER(TRIM(epgChannelId)) NOT IN (SELECT DISTINCT epgChannelId FROM epg_programmes)")
            .Bind("$sourceId", sourceId);
        return await ReadStringsAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Every catch-up channel, across every source — the ones whose past programmes can still be
    /// replayed, and therefore the only ones whose history is worth keeping.
    /// </summary>
    public static async Task<List<ChannelEntity>> AllCatchupChannelsAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM channels WHERE catchup = 1");
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Largest archive window (days) across these sources' catch-up channels — 0 if none have catch-up.
    /// Drives how far back the Guide extends so archived programmes are visible.
    /// </summary>
    public static async Task<int> MaxCatchupDaysAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT COALESCE(MAX(catchupDays), 0) FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND catchup = 1";
        await using var command = connection.Command(sql).BindList("sourceIds", sourceIds);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>How many channels advertise catch-up/archive — surfaced in the Guide so the user knows their provider supports it.</summary>
    public static async Task<int> CountCatchupAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT COUNT(*) FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND catchup = 1";
        await using var command = connection.Command(sql).BindList("sourceIds", sourceIds);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Channels that actually HAVE programmes in the window — so the guide never wastes its row limit
    /// on channels without data. The id match is case/whitespace-insensitive: XMLTV channel ids often
    /// differ from the panel's epg_channel_id in case.
    /// </summary>
    public static async Task<List<ChannelEntity>> ChannelsWithGuideAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        string key,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "AND epgChannelId IS NOT NULL AND epgChannelId != '' " +
            "AND ($key = '' OR nameKey LIKE '%' || $key || '%') " +
            "AND LOWER(TRIM(epgChannelId)) IN (" +
            $"  SELECT DISTINCT epgChannelId FROM epg_programmes WHERE sourceId IN ({MobileSql.InList("sourceIdsProgrammes", sourceIds.Count)})" +
            ") ORDER BY number ASC, name ASC LIMIT $limit";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .BindList("sourceIdsProgrammes", sourceIds)
            .Bind("$key", key)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Every channel with or without guide data, same order — the TV Guide with Show › Channels without guide on.</summary>
    public static async Task<List<ChannelEntity>> ChannelsForGuideAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        string key,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "AND ($key = '' OR nameKey LIKE '%' || $key || '%') ORDER BY number ASC, name ASC LIMIT $limit";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .Bind("$key", key)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Channels matching these remoteIds (Xtream stream ids) — to resolve smart-matched channels in bulk.</summary>
    public static async Task<List<ChannelEntity>> FindByRemoteIdsAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<string> remoteIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(remoteIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            $"AND remoteId IN ({MobileSql.InList("remoteIds", remoteIds.Count)})";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .BindList("remoteIds", remoteIds);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ChannelEntity>> FindByRemoteIdsAsync(
        SqliteConnection connection,
        long sourceId,
        IReadOnlyList<string> remoteIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(remoteIds);
        var sql =
            "SELECT * FROM channels WHERE sourceId = $sourceId " +
            $"AND remoteId IN ({MobileSql.InList("remoteIds", remoteIds.Count)})";
        await using var command = connection
            .Command(sql)
            .Bind("$sourceId", sourceId)
            .BindList("remoteIds", remoteIds);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<string>> RemoteIdsForSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT remoteId FROM channels WHERE sourceId = $sourceId AND remoteId IS NOT NULL")
            .Bind("$sourceId", sourceId);
        return await ReadStringsAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A few of the source's live URLs containing <paramref name="pattern"/> (a <c>LIKE</c> pattern
    /// such as <c>%.mp4%</c>). A coarse filter so the startup check never loads the whole catalogue.
    /// </summary>
    public static async Task<List<string>> StreamUrlsLikeAsync(SqliteConnection connection, long sourceId, string pattern, int limit, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT streamUrl FROM channels WHERE sourceId = $sourceId AND streamUrl LIKE $pattern LIMIT $limit")
            .Bind("$sourceId", sourceId)
            .Bind("$pattern", pattern)
            .Bind("$limit", limit);
        return await ReadStringsAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Each channel's provider id alongside the guide key it is actually stored under — what a Stalker
    /// portal's own guide needs to line up: the portal keys its guide by its own channel id, but a
    /// channel whose portal row carried an <c>xmltv_id</c> is stored under <em>that</em> instead.
    /// </summary>
    public static async Task<List<ChannelGuideKey>> GuideKeysForSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT remoteId, epgChannelId FROM channels WHERE sourceId = $sourceId AND remoteId IS NOT NULL AND epgChannelId IS NOT NULL")
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var keys = new List<ChannelGuideKey>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            keys.Add(new ChannelGuideKey(reader.GetString(0), reader.GetString(1)));
        }

        return keys;
    }

    /// <summary>
    /// Any one stream id from this source — the "Test HLS support" probe needs a channel to ask about,
    /// and an already-synced playlist can supply one without a network round-trip.
    /// </summary>
    public static async Task<string?> AnyRemoteIdAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT remoteId FROM channels WHERE sourceId = $sourceId AND remoteId IS NOT NULL LIMIT 1")
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetNullableString(0) : null;
    }

    /// <summary>Prune scope for the per-category sync fallback — see MovieDao.remoteIdsInCategories.</summary>
    public static async Task<List<string>> RemoteIdsInCategoriesAsync(
        SqliteConnection connection,
        long sourceId,
        IReadOnlyList<long> categoryIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(categoryIds);
        var sql =
            "SELECT remoteId FROM channels WHERE sourceId = $sourceId " +
            $"AND categoryId IN ({MobileSql.InList("categoryIds", categoryIds.Count)}) AND remoteId IS NOT NULL";
        await using var command = connection
            .Command(sql)
            .Bind("$sourceId", sourceId)
            .BindList("categoryIds", categoryIds);
        return await ReadStringsAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ContentHashProjection>> ContentHashesForSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT remoteId, id, contentHash, sortOrder FROM channels WHERE sourceId = $sourceId AND remoteId IS NOT NULL")
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ContentHashProjection>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new ContentHashProjection(
                Id: reader.GetInt64(1),
                RemoteId: reader.GetString(0),
                ContentHash: reader.GetInt32(2),
                SortOrder: reader.GetInt32(3)));
        }

        return rows;
    }

    /// <summary>
    /// Write only the position of a row whose content did not change. The whole point is what it does
    /// <em>not</em> touch: Room's <c>@Update</c> writes every column — one measured resync had 1,397
    /// real changes producing 255,775 of those.
    /// </summary>
    public static async Task SetSortOrderAsync(SqliteConnection connection, long id, int sortOrder, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE channels SET sortOrder = $sortOrder WHERE id = $id")
            .Bind("$sortOrder", sortOrder)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>One transaction for the whole batch; without it each statement pays its own commit.</summary>
    public static Task ApplyPositionMovesAsync(
        SqliteConnection connection,
        IReadOnlyList<long> ids,
        IReadOnlyList<int> sortOrders,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(sortOrders);
        return MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                for (var i = 0; i < ids.Count; i++)
                {
                    await SetSortOrderAsync(conn, ids[i], sortOrders[i], token).ConfigureAwait(false);
                }
            },
            ct);
    }

    /// <summary>Every channel of a source in playlist order, with its number — what <c>PlaylistNumbering</c> works from.</summary>
    public static async Task<List<ChannelNumberProjection>> NumbersForSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT id, remoteId, sortOrder, number FROM channels WHERE sourceId = $sourceId ORDER BY sortOrder ASC, id ASC")
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ChannelNumberProjection>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new ChannelNumberProjection(
                Id: reader.GetInt64(0),
                RemoteId: reader.GetNullableString(1),
                SortOrder: reader.GetInt32(2),
                Number: reader.GetNullableInt32(3)));
        }

        return rows;
    }

    /// <summary>Sets only the number, for the same reason <see cref="SetSortOrderAsync"/> sets only the position.</summary>
    public static async Task SetNumberAsync(SqliteConnection connection, long id, int? number, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE channels SET number = $number WHERE id = $id")
            .Bind("$number", number)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static Task ApplyNumbersAsync(
        SqliteConnection connection,
        IReadOnlyList<long> ids,
        IReadOnlyList<int?> numbers,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(numbers);
        return MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                for (var i = 0; i < ids.Count; i++)
                {
                    await SetNumberAsync(conn, ids[i], numbers[i], token).ConfigureAwait(false);
                }
            },
            ct);
    }

    /// <summary>
    /// Shift every row of this source whose position lies in a span. Removing two channels near the top
    /// of a 30,000-channel list moves all 30,000 below them by exactly -2: one statement, not 30,000
    /// writes. The caller has already proved the span contains nothing but the rows it means to move.
    /// </summary>
    public static async Task ShiftSortOrdersAsync(SqliteConnection connection, long sourceId, int fromSortOrder, int toSortOrder, int delta, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE channels SET sortOrder = sortOrder + $delta WHERE sourceId = $sourceId AND sortOrder BETWEEN $fromSortOrder AND $toSortOrder")
            .Bind("$delta", delta)
            .Bind("$sourceId", sourceId)
            .Bind("$fromSortOrder", fromSortOrder)
            .Bind("$toSortOrder", toSortOrder);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Takes <see cref="ParkedSortOrder"/> off the rows <see cref="ApplyPositionRangesAsync"/> parked.</summary>
    public static async Task UnparkSortOrdersAsync(SqliteConnection connection, long sourceId, int parked = ParkedSortOrder, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE channels SET sortOrder = sortOrder - $parked WHERE sourceId = $sourceId AND sortOrder >= $parked / 2")
            .Bind("$parked", parked)
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Every range parks its rows (see <see cref="ParkedSortOrder"/>), so no range shifts a row twice.</summary>
    public static Task ApplyPositionRangesAsync(
        SqliteConnection connection,
        long sourceId,
        IReadOnlyList<int> froms,
        IReadOnlyList<int> tos,
        IReadOnlyList<int> deltas,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(froms);
        ArgumentNullException.ThrowIfNull(tos);
        ArgumentNullException.ThrowIfNull(deltas);
        return MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                for (var i = 0; i < froms.Count; i++)
                {
                    await ShiftSortOrdersAsync(conn, sourceId, froms[i], tos[i], deltas[i] + ParkedSortOrder, token).ConfigureAwait(false);
                }

                await UnparkSortOrdersAsync(conn, sourceId, ParkedSortOrder, token).ConfigureAwait(false);
            },
            ct);
    }

    // --- Direct tune (channel-number lookup) ---

    /// <summary>
    /// All channels whose provider number matches <paramref name="number"/> in the given sources.
    /// Non-unique because provider data can contain duplicates; the caller applies visibility and
    /// zap-context policy.
    /// </summary>
    public static async Task<List<ChannelEntity>> FindByNumberAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, int number, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND number = $number " +
            "ORDER BY sourceId ASC, sortOrder ASC, name ASC, id ASC";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .Bind("$number", number);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Bounded window of channels in provider order AFTER <paramref name="afterSortOrder"/>/
    /// <paramref name="afterId"/> within a category. Combined with <see cref="ChannelsBeforeCategoryAsync"/>
    /// to build a neighbourhood around a tuned channel. Ordered by (sortOrder, id) to match the cursor
    /// predicate — avoids mismatch when sortOrder ties.
    /// </summary>
    public static async Task<List<ChannelEntity>> ChannelsAfterCategoryAsync(
        SqliteConnection connection,
        long categoryId,
        int afterSortOrder,
        long afterId,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT * FROM channels WHERE categoryId = $categoryId " +
                "AND (sortOrder > $afterSortOrder OR (sortOrder = $afterSortOrder AND id > $afterId)) " +
                "ORDER BY sortOrder ASC, id ASC LIMIT $limit")
            .Bind("$categoryId", categoryId)
            .Bind("$afterSortOrder", afterSortOrder)
            .Bind("$afterId", afterId)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Bounded window of channels in provider order BEFORE <paramref name="beforeSortOrder"/>/<paramref name="beforeId"/> within a category.</summary>
    public static async Task<List<ChannelEntity>> ChannelsBeforeCategoryAsync(
        SqliteConnection connection,
        long categoryId,
        int beforeSortOrder,
        long beforeId,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT * FROM channels WHERE categoryId = $categoryId " +
                "AND (sortOrder < $beforeSortOrder OR (sortOrder = $beforeSortOrder AND id < $beforeId)) " +
                "ORDER BY sortOrder DESC, id DESC LIMIT $limit")
            .Bind("$categoryId", categoryId)
            .Bind("$beforeSortOrder", beforeSortOrder)
            .Bind("$beforeId", beforeId)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Bounded window of channels in provider order AFTER <paramref name="afterSortOrder"/>/<paramref name="afterId"/> within a source.</summary>
    public static async Task<List<ChannelEntity>> ChannelsAfterSourceAsync(
        SqliteConnection connection,
        long sourceId,
        int afterSortOrder,
        long afterId,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT * FROM channels WHERE sourceId = $sourceId " +
                "AND (sortOrder > $afterSortOrder OR (sortOrder = $afterSortOrder AND id > $afterId)) " +
                "ORDER BY sortOrder ASC, id ASC LIMIT $limit")
            .Bind("$sourceId", sourceId)
            .Bind("$afterSortOrder", afterSortOrder)
            .Bind("$afterId", afterId)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Bounded window of channels in provider order BEFORE <paramref name="beforeSortOrder"/>/<paramref name="beforeId"/> within a source.</summary>
    public static async Task<List<ChannelEntity>> ChannelsBeforeSourceAsync(
        SqliteConnection connection,
        long sourceId,
        int beforeSortOrder,
        long beforeId,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT * FROM channels WHERE sourceId = $sourceId " +
                "AND (sortOrder < $beforeSortOrder OR (sortOrder = $beforeSortOrder AND id < $beforeId)) " +
                "ORDER BY sortOrder DESC, id DESC LIMIT $limit")
            .Bind("$sourceId", sourceId)
            .Bind("$beforeSortOrder", beforeSortOrder)
            .Bind("$beforeId", beforeId)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task DeleteByRemoteIdsAsync(SqliteConnection connection, long sourceId, IReadOnlyList<string> remoteIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(remoteIds);
        var sql =
            "DELETE FROM channels WHERE sourceId = $sourceId " +
            $"AND remoteId IN ({MobileSql.InList("remoteIds", remoteIds.Count)})";
        await using var command = connection
            .Command(sql)
            .Bind("$sourceId", sourceId)
            .BindList("remoteIds", remoteIds);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // --- Browsing (each list has a playlist-order and an A–Z variant; the sort chip picks one) ---

    public static async Task<List<ChannelEntity>> PagingByCategoryAsync(SqliteConnection connection, long categoryId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM channels WHERE categoryId = $categoryId ORDER BY sortOrder ASC, name ASC")
            .Bind("$categoryId", categoryId);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ChannelEntity>> PagingByCategoryAlphaAsync(SqliteConnection connection, long categoryId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM channels WHERE categoryId = $categoryId ORDER BY nameKey ASC, name ASC")
            .Bind("$categoryId", categoryId);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ChannelEntity>> PagingAllAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "ORDER BY nameKey ASC, name ASC";
        await using var command = connection.Command(sql).BindList("sourceIds", sourceIds);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ChannelEntity>> PagingAllOriginalAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "ORDER BY sourceId ASC, sortOrder ASC, name ASC";
        await using var command = connection.Command(sql).BindList("sourceIds", sourceIds);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    // --- Catch-up rail: every channel whose provider advertises an archive. A filter over the same
    //     rows as ALL, so it needs no sync work and stays correct after every re-sync.

    public static async Task<List<ChannelEntity>> PagingCatchupAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "AND catchup = 1 ORDER BY nameKey ASC, name ASC";
        await using var command = connection.Command(sql).BindList("sourceIds", sourceIds);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ChannelEntity>> PagingCatchupOriginalAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "AND catchup = 1 ORDER BY sourceId ASC, sortOrder ASC, name ASC";
        await using var command = connection.Command(sql).BindList("sourceIds", sourceIds);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    // --- Manual order (Move) — LEFT JOIN content_order; a row with a saved position keeps it, the rest
    //     follow A–Z or the provider/playlist order around it. ---

    /// <summary>
    /// Moved rows keep their saved position; the rest follow <paramref name="alpha"/> (A–Z) or the
    /// playlist order around them — the same rule as <c>placePinned</c> for categories.
    /// </summary>
    public static async Task<List<ChannelEntity>> PagingByCategoryManualAsync(
        SqliteConnection connection,
        long categoryId,
        long profileId,
        string contextKey,
        bool alpha,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "WITH base AS (SELECT c.id AS id, c.sortOrder AS so, c.name AS nm, c.nameKey AS nk, 0 AS mp, o.position AS pos " +
                "FROM channels c " +
                "LEFT JOIN content_order o ON o.itemId = c.id AND o.profileId = $profileId AND o.mediaType = 'LIVE' AND o.contextKey = $contextKey " +
                "WHERE c.categoryId = $categoryId), " +
                "slots AS (SELECT id, pos - (ROW_NUMBER() OVER (ORDER BY pos, id) - 1) AS slot, 0 AS grp, pos AS tie FROM base WHERE pos IS NOT NULL " +
                "UNION ALL SELECT id, ROW_NUMBER() OVER (ORDER BY CASE WHEN $alpha THEN nk END, mp, so, nm) - 1 AS slot, 1 AS grp, 0 AS tie FROM base WHERE pos IS NULL) " +
                "SELECT c.* FROM channels c INNER JOIN slots sl ON sl.id = c.id ORDER BY sl.slot, sl.grp, sl.tie")
            .Bind("$profileId", profileId)
            .Bind("$contextKey", contextKey)
            .Bind("$categoryId", categoryId)
            .Bind("$alpha", alpha);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ChannelEntity>> PagingFavoritesManualAsync(
        SqliteConnection connection,
        long profileId,
        string contextKey,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            "SELECT c.* FROM channels c " +
            "INNER JOIN favorites f ON f.itemId = c.id AND f.mediaType = 'LIVE' " +
            "LEFT JOIN content_order o ON o.itemId = c.id AND o.profileId = $profileId AND o.mediaType = 'LIVE' AND o.contextKey = $contextKey " +
            $"WHERE f.profileId = $profileId AND c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "ORDER BY (CASE WHEN o.position IS NULL THEN 1 ELSE 0 END), o.position, f.addedAt DESC";
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .Bind("$contextKey", contextKey)
            .BindList("sourceIds", sourceIds);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Bounded snapshot of a folder in manual order, for the Move session's in-memory reorder. Moved
    /// rows keep their saved position; the rest follow <paramref name="alpha"/> (A–Z) or the playlist
    /// order around them.
    /// </summary>
    public static async Task<List<ChannelEntity>> SnapshotByCategoryManualAsync(
        SqliteConnection connection,
        long categoryId,
        long profileId,
        string contextKey,
        bool alpha,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "WITH base AS (SELECT c.id AS id, c.sortOrder AS so, c.name AS nm, c.nameKey AS nk, 0 AS mp, o.position AS pos " +
                "FROM channels c " +
                "LEFT JOIN content_order o ON o.itemId = c.id AND o.profileId = $profileId AND o.mediaType = 'LIVE' AND o.contextKey = $contextKey " +
                "WHERE c.categoryId = $categoryId), " +
                "slots AS (SELECT id, pos - (ROW_NUMBER() OVER (ORDER BY pos, id) - 1) AS slot, 0 AS grp, pos AS tie FROM base WHERE pos IS NOT NULL " +
                "UNION ALL SELECT id, ROW_NUMBER() OVER (ORDER BY CASE WHEN $alpha THEN nk END, mp, so, nm) - 1 AS slot, 1 AS grp, 0 AS tie FROM base WHERE pos IS NULL) " +
                "SELECT c.* FROM channels c INNER JOIN slots sl ON sl.id = c.id ORDER BY sl.slot, sl.grp, sl.tie LIMIT $limit")
            .Bind("$profileId", profileId)
            .Bind("$contextKey", contextKey)
            .Bind("$categoryId", categoryId)
            .Bind("$alpha", alpha)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Bounded snapshot across all of a profile's playlists, in provider order — the in-player zap /
    /// channel-list fallback for a channel that has no category of its own.
    /// </summary>
    public static async Task<List<ChannelEntity>> SnapshotAllAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "ORDER BY sourceId ASC, sortOrder ASC, name ASC LIMIT $limit";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Bounded snapshot of the Catch-up rail in provider order — the in-player category sheet's pick.</summary>
    public static async Task<List<ChannelEntity>> SnapshotCatchupAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "AND catchup = 1 ORDER BY sourceId ASC, sortOrder ASC, name ASC LIMIT $limit";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Bounded snapshot of Favorites in manual order, for the Move session's in-memory reorder.</summary>
    public static async Task<List<ChannelEntity>> SnapshotFavoritesManualAsync(
        SqliteConnection connection,
        long profileId,
        string contextKey,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            "SELECT c.* FROM channels c " +
            "INNER JOIN favorites f ON f.itemId = c.id AND f.mediaType = 'LIVE' " +
            "LEFT JOIN content_order o ON o.itemId = c.id AND o.profileId = $profileId AND o.mediaType = 'LIVE' AND o.contextKey = $contextKey " +
            $"WHERE f.profileId = $profileId AND c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "ORDER BY (CASE WHEN o.position IS NULL THEN 1 ELSE 0 END), o.position, f.addedAt DESC LIMIT $limit";
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .Bind("$contextKey", contextKey)
            .BindList("sourceIds", sourceIds)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    // --- Counts ---

    public static async Task<int> CountByCategoryAsync(SqliteConnection connection, long categoryId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT COUNT(*) FROM channels WHERE categoryId = $categoryId")
            .Bind("$categoryId", categoryId);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary><see cref="CountByCategoryAsync"/> for every category of <paramref name="sourceIds"/> at once — the counts beside each Live TV group.</summary>
    public static async Task<List<CategoryItemCount>> ObserveCountsByCategoryAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            "SELECT categoryId, COUNT(*) AS itemCount FROM channels " +
            $"WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND categoryId IS NOT NULL GROUP BY categoryId";
        await using var command = connection.Command(sql).BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<CategoryItemCount>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new CategoryItemCount(reader.GetInt64(0), (int)reader.GetInt64(1)));
        }

        return rows;
    }

    public static async Task<int> CountAllAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql = $"SELECT COUNT(*) FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})";
        await using var command = connection.Command(sql).BindList("sourceIds", sourceIds);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>"All Channels" count with hidden categories excluded (matches the filtered ALL list).</summary>
    public static async Task<int> CountAllExcludingAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<long> excludedCategoryIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(excludedCategoryIds);
        var sql =
            $"SELECT COUNT(*) FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            $"AND (categoryId IS NULL OR categoryId NOT IN ({MobileSql.InList("excludedCategoryIds", excludedCategoryIds.Count)}))";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .BindList("excludedCategoryIds", excludedCategoryIds);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<int> CountForSourceOnceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT COUNT(*) FROM channels WHERE sourceId = $sourceId")
            .Bind("$sourceId", sourceId);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Observed catch-up channel count — drives the Live TV list count AND whether the Catch-up rail
    /// entry is offered at all (a provider with no archive must not get a permanently empty folder).
    /// </summary>
    public static async Task<int> ObserveCatchupCountAsync(SqliteConnection connection, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT COUNT(*) FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND catchup = 1";
        await using var command = connection.Command(sql).BindList("sourceIds", sourceIds);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary><see cref="ObserveCatchupCountAsync"/> without the channels filed under <paramref name="excluded"/> (locked categories).</summary>
    public static async Task<int> ObserveCatchupCountExcludingAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<long> excluded,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(excluded);
        var sql =
            $"SELECT COUNT(*) FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND catchup = 1 " +
            $"AND (categoryId IS NULL OR categoryId NOT IN ({MobileSql.InList("excluded", excluded.Count)}))";
        await using var command = connection
            .Command(sql)
            .BindList("sourceIds", sourceIds)
            .BindList("excluded", excluded);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    // --- Search (FTS4) ---

    public static async Task<List<ChannelEntity>> SearchAsync(SqliteConnection connection, string query, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "AND id IN (SELECT rowid FROM channels_fts WHERE channels_fts MATCH $query) ORDER BY nameKey ASC, name ASC";
        await using var command = connection
            .Command(sql)
            .Bind("$query", query)
            .BindList("sourceIds", sourceIds);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    // --- Inline folder-scoped search (substring LIKE, matches the user's expectation) ---

    public static async Task<List<ChannelEntity>> SearchAllAsync(SqliteConnection connection, string key, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "AND nameKey LIKE '%' || $key || '%' ORDER BY nameKey ASC, name ASC";
        await using var command = connection
            .Command(sql)
            .Bind("$key", key)
            .BindList("sourceIds", sourceIds);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ChannelEntity>> SearchInCategoryAsync(SqliteConnection connection, string key, long categoryId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM channels WHERE categoryId = $categoryId AND nameKey LIKE '%' || $key || '%' ORDER BY sortOrder ASC, name ASC")
            .Bind("$key", key)
            .Bind("$categoryId", categoryId);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ChannelEntity>> SearchCatchupAsync(SqliteConnection connection, string key, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "AND catchup = 1 AND nameKey LIKE '%' || $key || '%' ORDER BY nameKey ASC, name ASC";
        await using var command = connection
            .Command(sql)
            .Bind("$key", key)
            .BindList("sourceIds", sourceIds);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Bounded list for global search (across all of a profile's sources).</summary>
    public static async Task<List<ChannelEntity>> SearchListAsync(
        SqliteConnection connection,
        string key,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            $"SELECT * FROM channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "AND nameKey LIKE '%' || $key || '%' ORDER BY nameKey ASC, name ASC LIMIT $limit";
        await using var command = connection
            .Command(sql)
            .Bind("$key", key)
            .BindList("sourceIds", sourceIds)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Global search with the channel's category name joined in — lets results show
    /// "category · #number" so near-identical feeds (e.g. several "ABC") are distinguishable.
    /// </summary>
    public static async Task<List<ChannelSearchResult>> SearchListDetailedAsync(
        SqliteConnection connection,
        string key,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            "SELECT c.*, cat.name AS categoryName FROM channels c " +
            "LEFT JOIN categories cat ON c.categoryId = cat.id " +
            $"WHERE c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND c.nameKey LIKE '%' || $key || '%' " +
            "ORDER BY c.nameKey ASC, c.name ASC LIMIT $limit";
        await using var command = connection
            .Command(sql)
            .Bind("$key", key)
            .BindList("sourceIds", sourceIds)
            .Bind("$limit", limit);
        return await ReadSearchResultsAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>FTS-backed variant of <see cref="SearchListDetailedAsync"/> for global as-you-type search.</summary>
    public static async Task<List<ChannelSearchResult>> SearchListDetailedFtsAsync(
        SqliteConnection connection,
        string ftsQuery,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            "SELECT c.*, cat.name AS categoryName FROM channels c " +
            "LEFT JOIN categories cat ON c.categoryId = cat.id " +
            $"WHERE c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "AND c.id IN (SELECT rowid FROM channels_fts WHERE channels_fts MATCH $ftsQuery) " +
            "ORDER BY c.nameKey ASC, c.name ASC LIMIT $limit";
        await using var command = connection
            .Command(sql)
            .Bind("$ftsQuery", ftsQuery)
            .BindList("sourceIds", sourceIds)
            .Bind("$limit", limit);
        return await ReadSearchResultsAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ChannelEntity>> SearchFavoritesAsync(
        SqliteConnection connection,
        string key,
        long profileId,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            "SELECT c.* FROM channels c INNER JOIN favorites f ON f.itemId = c.id AND f.mediaType = 'LIVE' " +
            $"WHERE f.profileId = $profileId AND c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "AND c.nameKey LIKE '%' || $key || '%' ORDER BY f.addedAt DESC";
        await using var command = connection
            .Command(sql)
            .Bind("$key", key)
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ChannelEntity>> SearchHistoryAsync(
        SqliteConnection connection,
        string key,
        long profileId,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            "SELECT c.* FROM channels c INNER JOIN watch_history h ON h.itemId = c.id AND h.mediaType = 'LIVE' " +
            $"WHERE h.profileId = $profileId AND c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "AND c.nameKey LIKE '%' || $key || '%' ORDER BY h.watchedAt DESC";
        await using var command = connection
            .Command(sql)
            .Bind("$key", key)
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    // --- Favorites / History (profile-scoped) ---

    public static async Task<List<ChannelEntity>> PagingFavoritesAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT c.* FROM channels c " +
                "INNER JOIN favorites f ON f.itemId = c.id AND f.mediaType = 'LIVE' " +
                "WHERE f.profileId = $profileId ORDER BY f.addedAt DESC")
            .Bind("$profileId", profileId);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ChannelEntity>> FavoritesListAlphaAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT c.* FROM channels c " +
                "INNER JOIN favorites f ON f.itemId = c.id AND f.mediaType = 'LIVE' " +
                "WHERE f.profileId = $profileId ORDER BY c.nameKey ASC, c.id ASC")
            .Bind("$profileId", profileId);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Counts via the same join the list uses, so the badge can't show favorites whose channel id went
    /// stale on a re-sync (the old "(2) but the folder is empty" bug) before the relink purges them.
    /// </summary>
    public static async Task<int> CountFavoritesAsync(SqliteConnection connection, long profileId, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            "SELECT COUNT(*) FROM favorites f INNER JOIN channels c ON c.id = f.itemId " +
            $"WHERE f.profileId = $profileId AND f.mediaType = 'LIVE' AND c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})";
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>History rail count, joined to channels so it can honor the active-playlist filter.</summary>
    public static async Task<int> CountHistoryAsync(SqliteConnection connection, long profileId, IReadOnlyList<long> sourceIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            "SELECT COUNT(*) FROM watch_history h INNER JOIN channels c ON c.id = h.itemId " +
            $"WHERE h.profileId = $profileId AND h.mediaType = 'LIVE' AND c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})";
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary><see cref="CountFavoritesAsync"/> without the channels filed under <paramref name="excluded"/> (locked categories).</summary>
    public static async Task<int> CountFavoritesExcludingAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<long> excluded,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(excluded);
        var sql =
            "SELECT COUNT(*) FROM favorites f INNER JOIN channels c ON c.id = f.itemId WHERE f.profileId = $profileId " +
            $"AND f.mediaType = 'LIVE' AND c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            $"AND (c.categoryId IS NULL OR c.categoryId NOT IN ({MobileSql.InList("excluded", excluded.Count)}))";
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds)
            .BindList("excluded", excluded);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary><see cref="CountHistoryAsync"/> without the channels filed under <paramref name="excluded"/> (locked categories).</summary>
    public static async Task<int> CountHistoryExcludingAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        IReadOnlyList<long> excluded,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        ArgumentNullException.ThrowIfNull(excluded);
        var sql =
            "SELECT COUNT(*) FROM watch_history h INNER JOIN channels c ON c.id = h.itemId WHERE h.profileId = $profileId " +
            $"AND h.mediaType = 'LIVE' AND c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            $"AND (c.categoryId IS NULL OR c.categoryId NOT IN ({MobileSql.InList("excluded", excluded.Count)}))";
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds)
            .BindList("excluded", excluded);
        return await ReadCountAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ChannelEntity>> PagingHistoryAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            "SELECT c.* FROM channels c " +
            "INNER JOIN watch_history h ON h.itemId = c.id AND h.mediaType = 'LIVE' " +
            $"WHERE h.profileId = $profileId AND c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) ORDER BY h.watchedAt DESC";
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Recently-watched row at the top of Live TV.</summary>
    public static async Task<List<ChannelEntity>> RecentlyWatchedAsync(SqliteConnection connection, long profileId, int limit, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT c.* FROM channels c " +
                "INNER JOIN watch_history h ON h.itemId = c.id AND h.mediaType = 'LIVE' " +
                "WHERE h.profileId = $profileId ORDER BY h.watchedAt DESC LIMIT $limit")
            .Bind("$profileId", profileId)
            .Bind("$limit", limit);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<ChannelWithWatchedAt>> RecentlyWatchedWithTimestampAsync(SqliteConnection connection, long profileId, int limit, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT c.*, h.watchedAt FROM channels c " +
                "INNER JOIN watch_history h ON h.itemId = c.id AND h.mediaType = 'LIVE' " +
                "WHERE h.profileId = $profileId ORDER BY h.watchedAt DESC LIMIT $limit")
            .Bind("$profileId", profileId)
            .Bind("$limit", limit);
        return await ReadWatchedAtAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Recently-watched live channels, filtered to the active playlist ids before the LIMIT is applied.</summary>
    public static async Task<List<ChannelWithWatchedAt>> RecentlyWatchedWithTimestampFilteredAsync(
        SqliteConnection connection,
        long profileId,
        IReadOnlyList<long> sourceIds,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        var sql =
            "SELECT c.*, h.watchedAt FROM channels c " +
            "INNER JOIN watch_history h ON h.itemId = c.id AND h.mediaType = 'LIVE' " +
            $"WHERE h.profileId = $profileId AND c.sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) " +
            "ORDER BY h.watchedAt DESC LIMIT $limit";
        await using var command = connection
            .Command(sql)
            .Bind("$profileId", profileId)
            .BindList("sourceIds", sourceIds)
            .Bind("$limit", limit);
        return await ReadWatchedAtAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Count beside each Live TV group, keyed by category. Defined here because this is the first DAO in
    /// the port that needs it; the Movies/Series DAOs project the same pair.
    /// </summary>
    public sealed record CategoryItemCount(long CategoryId, int ItemCount);

    /// <summary>Read helper for the <c>SELECT *</c> queries in this DAO.</summary>
    private static async Task<List<ChannelEntity>> ReadAllAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ChannelEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapChannel(reader));
        }

        return rows;
    }

    /// <summary>First row of a <c>SELECT *</c> query, or <c>null</c>.</summary>
    private static async Task<ChannelEntity?> ReadFirstAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapChannel(reader) : null;
    }

    /// <summary>All rows of a single-string-column query.</summary>
    private static async Task<List<string>> ReadStringsAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var values = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    /// <summary>Single <c>COUNT(*)</c>/aggregate row. SQLite returns it as a long; Room casts to Int.</summary>
    private static async Task<int> ReadCountAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    /// <summary>Search rows: <c>c.*</c> (22 channel columns) followed by the joined <c>categoryName</c>.</summary>
    private static async Task<List<ChannelSearchResult>> ReadSearchResultsAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ChannelSearchResult>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var channel = MobileMappers.MapChannel(reader);
            rows.Add(new ChannelSearchResult(channel, reader.GetNullableString(22)));
        }

        return rows;
    }

    /// <summary>History rows: <c>c.*</c> (22 channel columns) followed by the joined <c>watchedAt</c>.</summary>
    private static async Task<List<ChannelWithWatchedAt>> ReadWatchedAtAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ChannelWithWatchedAt>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var channel = MobileMappers.MapChannel(reader);
            rows.Add(new ChannelWithWatchedAt(channel, reader.GetInt64(22)));
        }

        return rows;
    }
}
