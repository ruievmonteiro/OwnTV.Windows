using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>SourceDao</c>. Flow-returning Room methods are snapshot reads here: WPF has no Room
/// <c>Flow</c>, so observing is a consumer concern and the SQL/projection stays identical.
/// </summary>
public static class SourceDao
{
    private const string Columns =
        "`id`, `name`, `type`, `url`, `username`, `password`, `mac`, `stalkerSerialNumber`, `stalkerDeviceId`, " +
        "`stalkerDeviceId2`, `stalkerSignature`, `userAgent`, `epgUrl`, `syncLive`, `syncMovies`, `syncSeries`, " +
        "`importPortalEpg`, `hlsSupported`, `preferHls`, `livePrerollSecs`, `liveEnginePreference`, `liveLatencyMode`, " +
        "`liveLatencyCustomSecs`, `maxConnections`, `maxConnectionsProbedAt`, `createdAt`, `lastSyncAt`, " +
        "`catchupTimezone`, `catchupOffsetMin`, `vodEnginePreference`, `liveTuneTimeoutSecs`, `httpReferer`, " +
        "`serverTimeZone`, `cleanChannelNames`, `channelNameStrip`, `ignoreConnectionLimit`, `catchupPreferHls`";

    private const string Values =
        "$id, $name, $type, $url, $username, $password, $mac, $stalkerSerialNumber, $stalkerDeviceId, " +
        "$stalkerDeviceId2, $stalkerSignature, $userAgent, $epgUrl, $syncLive, $syncMovies, $syncSeries, " +
        "$importPortalEpg, $hlsSupported, $preferHls, $livePrerollSecs, $liveEnginePreference, $liveLatencyMode, " +
        "$liveLatencyCustomSecs, $maxConnections, $maxConnectionsProbedAt, $createdAt, $lastSyncAt, " +
        "$catchupTimezone, $catchupOffsetMin, $vodEnginePreference, $liveTuneTimeoutSecs, $httpReferer, " +
        "$serverTimeZone, $cleanChannelNames, $channelNameStrip, $ignoreConnectionLimit, $catchupPreferHls";

    public static async Task<long> InsertAsync(SqliteConnection connection, SourceEntity source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO sources ({Columns}) VALUES ({Values})")
            .Bind("$id", source.Id == 0 ? null : source.Id)
            .Bind("$name", source.Name)
            .Bind("$type", MobileConverters.ToDb(source.Type))
            .Bind("$url", source.Url)
            .Bind("$username", source.Username)
            .Bind("$password", source.Password)
            .Bind("$mac", source.Mac)
            .Bind("$stalkerSerialNumber", source.StalkerSerialNumber)
            .Bind("$stalkerDeviceId", source.StalkerDeviceId)
            .Bind("$stalkerDeviceId2", source.StalkerDeviceId2)
            .Bind("$stalkerSignature", source.StalkerSignature)
            .Bind("$userAgent", source.UserAgent)
            .Bind("$epgUrl", source.EpgUrl)
            .Bind("$syncLive", source.SyncLive)
            .Bind("$syncMovies", source.SyncMovies)
            .Bind("$syncSeries", source.SyncSeries)
            .Bind("$importPortalEpg", source.ImportPortalEpg)
            .Bind("$hlsSupported", MobileConverters.ToDb(source.HlsSupported))
            .Bind("$preferHls", source.PreferHls)
            .Bind("$livePrerollSecs", source.LivePrerollSecs)
            .Bind("$liveEnginePreference", source.LiveEnginePreference)
            .Bind("$liveLatencyMode", source.LiveLatencyMode)
            .Bind("$liveLatencyCustomSecs", source.LiveLatencyCustomSecs)
            .Bind("$maxConnections", source.MaxConnections)
            .Bind("$maxConnectionsProbedAt", source.MaxConnectionsProbedAt)
            .Bind("$createdAt", source.CreatedAt)
            .Bind("$lastSyncAt", source.LastSyncAt)
            .Bind("$catchupTimezone", source.CatchupTimezone)
            .Bind("$catchupOffsetMin", source.CatchupOffsetMin)
            .Bind("$vodEnginePreference", source.VodEnginePreference)
            .Bind("$liveTuneTimeoutSecs", source.LiveTuneTimeoutSecs)
            .Bind("$httpReferer", source.HttpReferer)
            .Bind("$serverTimeZone", source.ServerTimeZone)
            .Bind("$cleanChannelNames", source.CleanChannelNames)
            .Bind("$channelNameStrip", source.ChannelNameStrip)
            .Bind("$ignoreConnectionLimit", source.IgnoreConnectionLimit)
            .Bind("$catchupPreferHls", source.CatchupPreferHls);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task UpdateAsync(SqliteConnection connection, SourceEntity source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        await using var command = connection
            .Command("""
                UPDATE sources SET `name` = $name, `type` = $type, `url` = $url, `username` = $username,
                    `password` = $password, `mac` = $mac, `stalkerSerialNumber` = $stalkerSerialNumber,
                    `stalkerDeviceId` = $stalkerDeviceId, `stalkerDeviceId2` = $stalkerDeviceId2,
                    `stalkerSignature` = $stalkerSignature, `userAgent` = $userAgent, `epgUrl` = $epgUrl,
                    `syncLive` = $syncLive, `syncMovies` = $syncMovies, `syncSeries` = $syncSeries,
                    `importPortalEpg` = $importPortalEpg, `hlsSupported` = $hlsSupported, `preferHls` = $preferHls,
                    `livePrerollSecs` = $livePrerollSecs, `liveEnginePreference` = $liveEnginePreference,
                    `liveLatencyMode` = $liveLatencyMode, `liveLatencyCustomSecs` = $liveLatencyCustomSecs,
                    `maxConnections` = $maxConnections, `maxConnectionsProbedAt` = $maxConnectionsProbedAt,
                    `createdAt` = $createdAt, `lastSyncAt` = $lastSyncAt, `catchupTimezone` = $catchupTimezone,
                    `catchupOffsetMin` = $catchupOffsetMin, `vodEnginePreference` = $vodEnginePreference,
                    `liveTuneTimeoutSecs` = $liveTuneTimeoutSecs, `httpReferer` = $httpReferer,
                    `serverTimeZone` = $serverTimeZone, `cleanChannelNames` = $cleanChannelNames,
                    `channelNameStrip` = $channelNameStrip, `ignoreConnectionLimit` = $ignoreConnectionLimit,
                    `catchupPreferHls` = $catchupPreferHls
                    WHERE id = $id
                """)
            .Bind("$name", source.Name)
            .Bind("$type", MobileConverters.ToDb(source.Type))
            .Bind("$url", source.Url)
            .Bind("$username", source.Username)
            .Bind("$password", source.Password)
            .Bind("$mac", source.Mac)
            .Bind("$stalkerSerialNumber", source.StalkerSerialNumber)
            .Bind("$stalkerDeviceId", source.StalkerDeviceId)
            .Bind("$stalkerDeviceId2", source.StalkerDeviceId2)
            .Bind("$stalkerSignature", source.StalkerSignature)
            .Bind("$userAgent", source.UserAgent)
            .Bind("$epgUrl", source.EpgUrl)
            .Bind("$syncLive", source.SyncLive)
            .Bind("$syncMovies", source.SyncMovies)
            .Bind("$syncSeries", source.SyncSeries)
            .Bind("$importPortalEpg", source.ImportPortalEpg)
            .Bind("$hlsSupported", MobileConverters.ToDb(source.HlsSupported))
            .Bind("$preferHls", source.PreferHls)
            .Bind("$livePrerollSecs", source.LivePrerollSecs)
            .Bind("$liveEnginePreference", source.LiveEnginePreference)
            .Bind("$liveLatencyMode", source.LiveLatencyMode)
            .Bind("$liveLatencyCustomSecs", source.LiveLatencyCustomSecs)
            .Bind("$maxConnections", source.MaxConnections)
            .Bind("$maxConnectionsProbedAt", source.MaxConnectionsProbedAt)
            .Bind("$createdAt", source.CreatedAt)
            .Bind("$lastSyncAt", source.LastSyncAt)
            .Bind("$catchupTimezone", source.CatchupTimezone)
            .Bind("$catchupOffsetMin", source.CatchupOffsetMin)
            .Bind("$vodEnginePreference", source.VodEnginePreference)
            .Bind("$liveTuneTimeoutSecs", source.LiveTuneTimeoutSecs)
            .Bind("$httpReferer", source.HttpReferer)
            .Bind("$serverTimeZone", source.ServerTimeZone)
            .Bind("$cleanChannelNames", source.CleanChannelNames)
            .Bind("$channelNameStrip", source.ChannelNameStrip)
            .Bind("$ignoreConnectionLimit", source.IgnoreConnectionLimit)
            .Bind("$catchupPreferHls", source.CatchupPreferHls)
            .Bind("$id", source.Id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task DeleteAsync(SqliteConnection connection, SourceEntity source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        await using var command = connection.Command("DELETE FROM sources WHERE id = $id").Bind("$id", source.Id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<SourceEntity?> GetByIdAsync(SqliteConnection connection, long id, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM sources WHERE id = $id").Bind("$id", id);
        var rows = await ReadAllAsync(command, ct).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <summary>Room <c>observeAll</c>: same SQL as <see cref="GetAllOnceAsync"/>, read as a snapshot.</summary>
    public static Task<List<SourceEntity>> ObserveAllAsync(SqliteConnection connection, CancellationToken ct = default) =>
        GetAllOnceAsync(connection, ct);

    public static async Task<List<SourceEntity>> GetAllOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM sources ORDER BY createdAt ASC");
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task MarkSyncedAsync(SqliteConnection connection, long id, long timestamp, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET lastSyncAt = $timestamp WHERE id = $id")
            .Bind("$timestamp", timestamp)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The verdict from "Test HLS support", which actually requested an <c>.m3u8</c> stream. Overwrites
    /// whatever the panel merely <em>claimed</em> at the last sync.
    /// </summary>
    public static async Task UpdateHlsSupportAsync(SqliteConnection connection, long id, HlsSupport hlsSupported, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET hlsSupported = $hlsSupported WHERE id = $id")
            .Bind("$hlsSupported", MobileConverters.ToDb(hlsSupported))
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// What the panel reported about HLS at the last sync. Deliberately does NOT overwrite a stored
    /// <see cref="HlsSupport.Supported"/> with <see cref="HlsSupport.Unsupported"/>: plenty of panels
    /// serve HLS without listing it in <c>allowed_output_formats</c>, so a proven "yes" from the test
    /// button must survive the next sync's weaker claim.
    /// </summary>
    public static async Task UpdateHlsSupportFromSyncAsync(SqliteConnection connection, long id, HlsSupport hlsSupported, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "UPDATE sources SET hlsSupported = $hlsSupported WHERE id = $id " +
                "AND ($hlsSupported = 1 OR hlsSupported != 1)")
            .Bind("$hlsSupported", MobileConverters.ToDb(hlsSupported))
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The provider's published limit, as a sync reads it — unless the limit was measured (Re-test),
    /// which outranks the panel's own number.
    /// </summary>
    public static async Task UpdateMaxConnectionsUnlessMeasuredAsync(SqliteConnection connection, long id, int maxConnections, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET maxConnections = $maxConnections WHERE id = $id AND maxConnectionsProbedAt <= 0")
            .Bind("$maxConnections", maxConnections)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Per-playlist "Ignore connection limit".</summary>
    public static async Task UpdateIgnoreConnectionLimitAsync(SqliteConnection connection, long id, bool ignore, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET ignoreConnectionLimit = $ignore WHERE id = $id")
            .Bind("$ignore", ignore)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Simultaneous streams the provider allows (Xtream <c>user_info.max_connections</c>); 0 = unknown.</summary>
    public static async Task UpdateMaxConnectionsAsync(SqliteConnection connection, long id, int maxConnections, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET maxConnections = $maxConnections WHERE id = $id")
            .Bind("$maxConnections", maxConnections)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The Xtream panel's own time zone (a <c>TimeZone</c> ID), read at every sync; null = not reported.</summary>
    public static async Task UpdateServerTimeZoneAsync(SqliteConnection connection, long id, string? zone, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET serverTimeZone = $zone WHERE id = $id")
            .Bind("$zone", zone)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Record a <em>measured</em> limit and when it was measured. A measurement that concluded nothing
    /// still has to be remembered as "we looked", or it would be repeated forever.
    /// </summary>
    public static async Task UpdateProbedConnectionsAsync(SqliteConnection connection, long id, int maxConnections, long probedAt, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET maxConnections = $maxConnections, maxConnectionsProbedAt = $probedAt WHERE id = $id")
            .Bind("$maxConnections", maxConnections)
            .Bind("$probedAt", probedAt)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Per-playlist "Pre-buffer" override in seconds; <c>-1</c> follows the global setting.</summary>
    public static async Task UpdateLivePrerollAsync(SqliteConnection connection, long id, int secs, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET livePrerollSecs = $secs WHERE id = $id")
            .Bind("$secs", secs)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Per-playlist Live TV engine override; <c>null</c> follows the global setting.</summary>
    public static async Task UpdateLiveEnginePreferenceAsync(SqliteConnection connection, long id, string? preference, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET liveEnginePreference = $preference WHERE id = $id")
            .Bind("$preference", preference)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Per-playlist Live latency override. The seconds are written alongside so a CUSTOM choice can
    /// never land without its value.
    /// </summary>
    public static async Task UpdateLiveLatencyAsync(SqliteConnection connection, long id, string? mode, int customSecs, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET liveLatencyMode = $mode, liveLatencyCustomSecs = $customSecs WHERE id = $id")
            .Bind("$mode", mode)
            .Bind("$customSecs", customSecs)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Per-playlist catch-up time zone. The offset is written alongside so a MANUAL choice can never
    /// land without its value.
    /// </summary>
    public static async Task UpdateCatchupTimezoneAsync(SqliteConnection connection, long id, string? mode, int? offsetMin, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET catchupTimezone = $mode, catchupOffsetMin = $offsetMin WHERE id = $id")
            .Bind("$mode", mode)
            .Bind("$offsetMin", offsetMin)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Per-playlist Movies &amp; Series engine; <c>null</c> follows the global setting.</summary>
    public static async Task UpdateVodEnginePreferenceAsync(SqliteConnection connection, long id, string? preference, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET vodEnginePreference = $preference WHERE id = $id")
            .Bind("$preference", preference)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Per-playlist "Give up after" in seconds (0 = never); <c>null</c> follows the global setting.</summary>
    public static async Task UpdateLiveTuneTimeoutAsync(SqliteConnection connection, long id, int? secs, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET liveTuneTimeoutSecs = $secs WHERE id = $id")
            .Bind("$secs", secs)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Per-playlist "Clean channel names" and the user's own words to remove (<c>null</c> = none).
    /// Takes effect at the playlist's next sync, which rewrites the names it changes.
    /// </summary>
    public static async Task UpdateChannelNameCleanupAsync(SqliteConnection connection, long id, bool enabled, string? strip, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE sources SET cleanChannelNames = $enabled, channelNameStrip = $strip WHERE id = $id")
            .Bind("$enabled", enabled)
            .Bind("$strip", strip)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // --- profile <-> source links (hybrid model) ---

    public static async Task LinkAsync(SqliteConnection connection, ProfileSourceEntity link, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        await using var command = connection
            .Command("INSERT OR IGNORE INTO profile_source (`profileId`, `sourceId`) VALUES ($profileId, $sourceId)")
            .Bind("$profileId", link.ProfileId)
            .Bind("$sourceId", link.SourceId);
        _ = await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Room <c>observeForProfile</c>: a snapshot read of the same join.</summary>
    public static async Task<List<SourceEntity>> ObserveForProfileAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command(
                "SELECT s.* FROM sources s " +
                "INNER JOIN profile_source ps ON ps.sourceId = s.id " +
                "WHERE ps.profileId = $profileId ORDER BY s.createdAt ASC")
            .Bind("$profileId", profileId);
        return await ReadAllAsync(command, ct).ConfigureAwait(false);
    }

    public static async Task<List<long>> SourceIdsForProfileAsync(SqliteConnection connection, long profileId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT sourceId FROM profile_source WHERE profileId = $profileId")
            .Bind("$profileId", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var ids = new List<long>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    public static async Task<List<long>> ProfileIdsForSourceAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT profileId FROM profile_source WHERE sourceId = $sourceId")
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var ids = new List<long>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    public static async Task<List<long>> AllSourceIdsAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT id FROM sources");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var ids = new List<long>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    public static async Task<List<ProfileSourceEntity>> AllLinksAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM profile_source");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var links = new List<ProfileSourceEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            links.Add(MobileMappers.MapProfileSource(reader));
        }

        return links;
    }

    /// <summary>Single read helper shared by the <c>SELECT *</c> queries in this DAO.</summary>
    private static async Task<List<SourceEntity>> ReadAllAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SourceEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapSource(reader));
        }

        return rows;
    }
}
