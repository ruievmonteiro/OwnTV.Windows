using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>EpgDao</c>. Flow-returning Room methods are exposed as snapshot reads here: WPF has no
/// Room <c>Flow</c>, so observing is a consumer concern while the SQL and projection stay identical.
/// </summary>
public static class EpgDao
{
    private const string ChannelColumns =
        "`id`, `sourceId`, `epgChannelId`, `displayName`, `iconUrl`, `normName`, `normId`";

    private const string ProgrammeColumns =
        "`id`, `sourceId`, `epgChannelId`, `startMs`, `stopMs`, `title`, `description`, `contentHash`, " +
        "`categories`, `year`, `rating`, `lengthMin`, `episode`";

    /// <summary>Lightweight guide-row projection: no synopsis, no hash and no XMLTV extras.</summary>
    private const string SummaryColumns =
        "id, sourceId, epgChannelId, startMs, stopMs, title, NULL AS description, 0 AS contentHash, " +
        "NULL AS categories, NULL AS year, NULL AS rating, NULL AS lengthMin, NULL AS episode";

    public static async Task<List<long>> UpsertChannelsAsync(
        SqliteConnection connection,
        IReadOnlyList<EpgChannelEntity> channels,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var ids = new List<long>(channels.Count);
        foreach (var channel in channels)
        {
            await using var command = connection
                .Command($"INSERT OR REPLACE INTO epg_channels ({ChannelColumns}) VALUES ($id, $sourceId, $epgChannelId, $displayName, $iconUrl, $normName, $normId)")
                .Bind("$id", channel.Id == 0 ? null : channel.Id)
                .Bind("$sourceId", channel.SourceId)
                .Bind("$epgChannelId", channel.EpgChannelId)
                .Bind("$displayName", channel.DisplayName)
                .Bind("$iconUrl", channel.IconUrl)
                .Bind("$normName", channel.NormName)
                .Bind("$normId", channel.NormId);
            ids.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return ids;
    }

    public static async Task<List<long>> UpsertProgrammesAsync(
        SqliteConnection connection,
        IReadOnlyList<EpgProgrammeEntity> programmes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(programmes);
        var ids = new List<long>(programmes.Count);
        foreach (var programme in programmes)
        {
            await using var command = connection
                .Command($"INSERT OR REPLACE INTO epg_programmes ({ProgrammeColumns}) VALUES ($id, $sourceId, $epgChannelId, $startMs, $stopMs, $title, $description, $contentHash, $categories, $year, $rating, $lengthMin, $episode)")
                .Bind("$id", programme.Id == 0 ? null : programme.Id)
                .Bind("$sourceId", programme.SourceId)
                .Bind("$epgChannelId", programme.EpgChannelId)
                .Bind("$startMs", programme.StartMs)
                .Bind("$stopMs", programme.StopMs)
                .Bind("$title", programme.Title)
                .Bind("$description", programme.Description)
                .Bind("$contentHash", programme.ContentHash)
                .Bind("$categories", programme.Categories)
                .Bind("$year", programme.Year)
                .Bind("$rating", programme.Rating)
                .Bind("$lengthMin", programme.LengthMin)
                .Bind("$episode", programme.Episode);
            ids.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return ids;
    }

    public static async Task ClearSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM epg_programmes WHERE sourceId = $sourceId")
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<List<EpgHashProjection>> EpgHashesForChannelAsync(
        SqliteConnection connection,
        long sourceId,
        string epgChannelId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT id, epgChannelId, startMs, contentHash FROM epg_programmes WHERE sourceId = $sourceId AND epgChannelId = $epgChannelId")
            .Bind("$sourceId", sourceId)
            .Bind("$epgChannelId", epgChannelId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<EpgHashProjection>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new EpgHashProjection(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetInt32(3)));
        }

        return rows;
    }

    public static async Task DeleteProgrammesByIdsAsync(
        SqliteConnection connection,
        IReadOnlyList<long> ids,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        await using var command = connection
            .Command($"DELETE FROM epg_programmes WHERE id IN ({MobileSql.InList("ids", ids.Count)})")
            .BindList("ids", ids);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task DeleteProgrammesForChannelsAsync(
        SqliteConnection connection,
        long sourceId,
        IReadOnlyList<string> epgChannelIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(epgChannelIds);
        await using var command = connection
            .Command($"DELETE FROM epg_programmes WHERE sourceId = $sourceId AND epgChannelId IN ({MobileSql.InList("epgChannelIds", epgChannelIds.Count)})")
            .Bind("$sourceId", sourceId)
            .BindList("epgChannelIds", epgChannelIds);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task PruneAsync(SqliteConnection connection, long before, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM epg_programmes WHERE stopMs < $before")
            .Bind("$before", before);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task PruneFutureAsync(SqliteConnection connection, long after, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM epg_programmes WHERE startMs > $after")
            .Bind("$after", after);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task PruneOutsideWindowAsync(
        SqliteConnection connection,
        long sourceId,
        long from,
        long to,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM epg_programmes WHERE sourceId = $sourceId AND (stopMs <= $from OR startMs >= $to)")
            .Bind("$sourceId", sourceId)
            .Bind("$from", from)
            .Bind("$to", to);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task ClearChannelForSourcesAsync(
        SqliteConnection connection,
        string epgChannelId,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        await using var command = connection
            .Command($"DELETE FROM epg_programmes WHERE epgChannelId = $epgChannelId AND sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})")
            .Bind("$epgChannelId", epgChannelId)
            .BindList("sourceIds", sourceIds);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<EpgProgrammeEntity?> PreviousProgrammeAsync(
        SqliteConnection connection,
        string epgChannelId,
        long now,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM epg_programmes WHERE epgChannelId = $epgChannelId AND stopMs <= $now ORDER BY stopMs DESC LIMIT 1")
            .Bind("$epgChannelId", epgChannelId)
            .Bind("$now", now);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapEpgProgramme(reader) : null;
    }

    public static async Task<List<EpgProgrammeEntity>> UpcomingAsync(
        SqliteConnection connection,
        string epgChannelId,
        long now,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM epg_programmes WHERE epgChannelId = $epgChannelId AND stopMs > $now ORDER BY startMs ASC LIMIT $limit")
            .Bind("$epgChannelId", epgChannelId)
            .Bind("$now", now)
            .Bind("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<EpgProgrammeEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapEpgProgramme(reader));
        }

        return rows;
    }

    public static async Task<int?> CoverageDaysAsync(SqliteConnection connection, string epgChannelId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT (MAX(stopMs) - MIN(startMs)) / 86400000 FROM epg_programmes WHERE epgChannelId = $epgChannelId")
            .Bind("$epgChannelId", epgChannelId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetNullableInt32(0) : null;
    }

    public static async Task<bool> HasProgrammesBetweenAsync(
        SqliteConnection connection,
        string epgChannelId,
        long from,
        long to,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT EXISTS(SELECT 1 FROM epg_programmes WHERE epgChannelId = $epgChannelId AND stopMs > $from AND startMs < $to)")
            .Bind("$epgChannelId", epgChannelId)
            .Bind("$from", from)
            .Bind("$to", to);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) && reader.GetInt64(0) != 0;
    }

    public static async Task<string?> ProgrammeDescriptionAsync(SqliteConnection connection, long programmeId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT description FROM epg_programmes WHERE id = $programmeId LIMIT 1")
            .Bind("$programmeId", programmeId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetNullableString(0) : null;
    }

    public static async Task<EpgProgrammeEntity?> ProgrammeByIdAsync(SqliteConnection connection, long programmeId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM epg_programmes WHERE id = $programmeId LIMIT 1")
            .Bind("$programmeId", programmeId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapEpgProgramme(reader) : null;
    }

    public static async Task<List<EpgProgrammeEntity>> ProgrammesForChannelAsync(
        SqliteConnection connection,
        string epgKey,
        long from,
        long to,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM epg_programmes WHERE epgChannelId = $epgKey AND startMs > $from - 86400000 AND stopMs > $from AND startMs < $to ORDER BY startMs ASC")
            .Bind("$epgKey", epgKey)
            .Bind("$from", from)
            .Bind("$to", to);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<EpgProgrammeEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapEpgProgramme(reader));
        }

        return rows;
    }

    public static async Task<List<EpgProgrammeEntity>> ProgrammeSummariesForChannelAsync(
        SqliteConnection connection,
        string epgKey,
        long from,
        long to,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT {SummaryColumns} FROM epg_programmes WHERE epgChannelId = $epgKey AND startMs > $from - 86400000 AND stopMs > $from AND startMs < $to ORDER BY startMs ASC")
            .Bind("$epgKey", epgKey)
            .Bind("$from", from)
            .Bind("$to", to);
        return await ReadProgrammeSummariesAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<EpgProgrammeEntity>> ProgrammeSummariesForChannelsAsync(
        SqliteConnection connection,
        IReadOnlyList<string> epgKeys,
        long from,
        long to,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(epgKeys);
        await using var command = connection
            .Command($"SELECT {SummaryColumns} FROM epg_programmes WHERE epgChannelId IN ({MobileSql.InList("epgKeys", epgKeys.Count)}) AND startMs > $from - 86400000 AND stopMs > $from AND startMs < $to ORDER BY epgChannelId ASC, startMs ASC")
            .BindList("epgKeys", epgKeys)
            .Bind("$from", from)
            .Bind("$to", to);
        return await ReadProgrammeSummariesAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Mobile <c>searchTitles</c>: ASCII queries go through SQLite's <c>LIKE</c>; anything else is
    /// matched case-folded here, because SQLite folds ASCII letters only.
    /// </summary>
    public static async Task<List<EpgProgrammeEntity>> SearchTitlesAsync(
        SqliteConnection connection,
        string query,
        long from,
        long to,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.All(static c => c < 128))
        {
            return await SearchTitlesAsciiAsync(connection, query, from, to, limit, ct).ConfigureAwait(false);
        }

        var key = NameKeyOf(query);
        var titles = await TitlesInWindowAsync(connection, from, to, ct).ConfigureAwait(false);
        var ids = new List<long>();
        foreach (var title in titles)
        {
            if (ids.Count == limit)
            {
                break;
            }

            if (NameKeyOf(title.Title).Contains(key, StringComparison.Ordinal))
            {
                ids.Add(title.Id);
            }
        }

        return ids.Count == 0
            ? new List<EpgProgrammeEntity>()
            : await ProgrammeSummariesByIdsAsync(connection, ids, ct).ConfigureAwait(false);
    }

    public static async Task<List<EpgProgrammeEntity>> SearchTitlesAsciiAsync(
        SqliteConnection connection,
        string query,
        long from,
        long to,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command($"SELECT {SummaryColumns} FROM epg_programmes WHERE startMs > $from - 86400000 AND startMs < $to AND stopMs > $from AND title LIKE '%' || $query || '%' ORDER BY startMs ASC LIMIT $limit")
            .Bind("$query", query)
            .Bind("$from", from)
            .Bind("$to", to)
            .Bind("$limit", limit);
        return await ReadProgrammeSummariesAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<EpgProgrammeTitle>> TitlesInWindowAsync(
        SqliteConnection connection,
        long from,
        long to,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT id, title FROM epg_programmes WHERE startMs > $from - 86400000 AND startMs < $to AND stopMs > $from ORDER BY startMs ASC")
            .Bind("$from", from)
            .Bind("$to", to);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<EpgProgrammeTitle>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new EpgProgrammeTitle(reader.GetInt64(0), reader.GetString(1)));
        }

        return rows;
    }

    public static async Task<List<EpgProgrammeEntity>> ProgrammeSummariesByIdsAsync(
        SqliteConnection connection,
        IReadOnlyList<long> ids,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        await using var command = connection
            .Command($"SELECT {SummaryColumns} FROM epg_programmes WHERE id IN ({MobileSql.InList("ids", ids.Count)}) ORDER BY startMs ASC")
            .BindList("ids", ids);
        return await ReadProgrammeSummariesAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<EpgProgrammeLite>> SportsProgrammesAsync(
        SqliteConnection connection,
        long from,
        long to,
        long minStop,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT id, epgChannelId, startMs, stopMs, title, categories FROM epg_programmes WHERE startMs >= $from AND startMs < $to AND +stopMs > $minStop LIMIT $limit")
            .Bind("$from", from)
            .Bind("$to", to)
            .Bind("$minStop", minStop)
            .Bind("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<EpgProgrammeLite>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new EpgProgrammeLite(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetString(4),
                reader.GetNullableString(5)));
        }

        return rows;
    }

    public static async Task<long?> NewestProgrammeIdAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT MAX(id) FROM epg_programmes");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetNullableInt64(0) : null;
    }

    public static async Task<List<EpgProgrammeText>> ProgrammeDescriptionsAsync(
        SqliteConnection connection,
        IReadOnlyList<long> ids,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        await using var command = connection
            .Command($"SELECT id, description FROM epg_programmes WHERE id IN ({MobileSql.InList("ids", ids.Count)}) AND description IS NOT NULL")
            .BindList("ids", ids);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<EpgProgrammeText>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new EpgProgrammeText(reader.GetInt64(0), reader.GetNullableString(1)));
        }

        return rows;
    }

    public static async Task<int> CountForSourcesAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        await using var command = connection
            .Command($"SELECT COUNT(*) FROM epg_programmes WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})")
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    public static async Task<int> CountUpcomingForChannelAsync(
        SqliteConnection connection,
        string epgChannelId,
        long now,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT COUNT(*) FROM epg_programmes WHERE epgChannelId = $epgChannelId AND stopMs > $now")
            .Bind("$epgChannelId", epgChannelId)
            .Bind("$now", now);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    public static async Task<List<string>> EpgIdsWithProgrammesAsync(
        SqliteConnection connection,
        IReadOnlyList<string> epgChannelIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(epgChannelIds);
        await using var command = connection
            .Command($"SELECT DISTINCT epgChannelId FROM epg_programmes WHERE epgChannelId IN ({MobileSql.InList("epgChannelIds", epgChannelIds.Count)})")
            .BindList("epgChannelIds", epgChannelIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    public static async Task<List<long>> FeedsCarryingAsync(
        SqliteConnection connection,
        IReadOnlyList<string> epgChannelIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(epgChannelIds);
        await using var command = connection
            .Command($"SELECT DISTINCT sourceId FROM epg_channels WHERE epgChannelId IN ({MobileSql.InList("epgChannelIds", epgChannelIds.Count)})")
            .BindList("epgChannelIds", epgChannelIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<long>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetInt64(0));
        }

        return rows;
    }

    public static async Task<int> CountForSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT COUNT(*) FROM epg_programmes WHERE sourceId = $sourceId")
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    public static async Task<int> CountGuideChannelsAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        await using var command = connection
            .Command($"SELECT COUNT(DISTINCT epgChannelId) FROM epg_programmes WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)})")
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (int)reader.GetInt64(0) : 0;
    }

    public static async Task<List<EpgChannelName>> GuideChannelNamesAsync(
        SqliteConnection connection,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT epgChannelId, displayName, normName, normId FROM epg_channels LIMIT $limit")
            .Bind("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<EpgChannelName>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new EpgChannelName(
                reader.GetString(0),
                reader.GetNullableString(1),
                reader.GetNullableString(2),
                reader.GetNullableString(3)));
        }

        return rows;
    }

    public static async Task<List<string>> GuideProgrammeChannelIdsAsync(
        SqliteConnection connection,
        int limit,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT DISTINCT epgChannelId FROM epg_programmes LIMIT $limit")
            .Bind("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    public static async Task<List<EpgChannelIcon>> ObserveChannelIconsAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        await using var command = connection
            .Command($"SELECT epgChannelId, iconUrl FROM epg_channels WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) AND iconUrl IS NOT NULL AND iconUrl != ''")
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<EpgChannelIcon>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new EpgChannelIcon(reader.GetString(0), reader.GetString(1)));
        }

        return rows;
    }

    public static async Task<List<long>> SourcesWithIconsForAsync(
        SqliteConnection connection,
        IReadOnlyList<string> epgChannelIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(epgChannelIds);
        await using var command = connection
            .Command($"SELECT DISTINCT sourceId FROM epg_channels WHERE epgChannelId IN ({MobileSql.InList("epgChannelIds", epgChannelIds.Count)}) AND iconUrl IS NOT NULL AND iconUrl != ''")
            .BindList("epgChannelIds", epgChannelIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<long>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetInt64(0));
        }

        return rows;
    }

    public static async Task<List<string>> EpgChannelIdsForSourceAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT epgChannelId FROM epg_channels WHERE sourceId = $sourceId")
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    public static async Task DeleteChannelsByEpgIdsAsync(
        SqliteConnection connection,
        long sourceId,
        IReadOnlyList<string> epgChannelIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(epgChannelIds);
        await using var command = connection
            .Command($"DELETE FROM epg_channels WHERE sourceId = $sourceId AND epgChannelId IN ({MobileSql.InList("epgChannelIds", epgChannelIds.Count)})")
            .Bind("$sourceId", sourceId)
            .BindList("epgChannelIds", epgChannelIds);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task ClearChannelsForSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM epg_channels WHERE sourceId = $sourceId")
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the lightweight programme projection by explicit ordinals: a partial SELECT must not be
    /// read through the <c>SELECT *</c> mapper.
    /// </summary>
    private static async Task<List<EpgProgrammeEntity>> ReadProgrammeSummariesAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<EpgProgrammeEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new EpgProgrammeEntity
            {
                Id = reader.GetInt64(0),
                SourceId = reader.GetInt64(1),
                EpgChannelId = reader.GetString(2),
                StartMs = reader.GetInt64(3),
                StopMs = reader.GetInt64(4),
                Title = reader.GetString(5),
                Description = reader.GetNullableString(6),
                ContentHash = reader.GetInt32(7),
                Categories = reader.GetNullableString(8),
                Year = reader.GetNullableInt32(9),
                Rating = reader.GetNullableString(10),
                LengthMin = reader.GetNullableInt32(11),
                Episode = reader.GetNullableString(12),
            });
        }

        return rows;
    }

    /// <summary>Mobile <c>nameKeyOf</c>: lowercased with the locale-neutral mapping.</summary>
    private static string NameKeyOf(string text) => text.ToLowerInvariant();
}
