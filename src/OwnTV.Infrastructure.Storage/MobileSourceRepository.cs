using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="ISourceRepository" />. Reads map Room <c>sources</c> +
/// <c>windows_source_extensions</c> (catchup days, original give-up ms, import origin, original
/// legacy kind) + <c>windows_source_epg_extensions</c> back to the legacy <see cref="Source" />
/// contract, mirroring <c>SqliteSourceRepository</c> update semantics (repository writes do not
/// touch <c>updatedAtMs</c>; clamps for hours/days/give-up are preserved). No legacy database.
/// </summary>
public sealed class MobileSourceRepository(MobileDatabase database) : ISourceRepository
{
    private const string SelectColumns = """
        s.id, s.name, s.type, s.url, COALESCE(w.updatedAtMs, s.createdAt), w.importOrigin,
        COALESCE(e.epgEnabled, 1), COALESCE(e.epgRefreshHours, 6), COALESCE(e.epgUseLogos, 1),
        e.epgLastSyncMs, COALESCE(e.epgStatus, 0), COALESCE(e.epgChannels, 0), COALESCE(e.epgProgrammes, 0),
        s.username, s.password, s.userAgent, s.httpReferer, s.preferHls,
        COALESCE(w.catchupDays, 0), s.catchupPreferHls, s.serverTimeZone,
        w.originalGiveUpMs, s.liveTuneTimeoutSecs, s.syncLive, s.syncMovies, s.syncSeries, w.originalKind
        """;

    private const string FromClause = """
        FROM sources s
        LEFT JOIN windows_source_extensions w ON w.sourceId = s.id
        LEFT JOIN windows_source_epg_extensions e ON e.sourceId = s.id
        """;

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<IReadOnlyList<Source>> ListAsync(CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command($"SELECT {SelectColumns} {FromClause} ORDER BY s.name, s.id;");
        var sources = new List<Source>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            sources.Add(Read(reader));
        }

        return sources;
    }

    public async Task<Source?> GetAsync(long id, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command($"SELECT {SelectColumns} {FromClause} WHERE s.id = $id;")
            .Bind("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task UpdateSourceAsync(
        long id,
        string name,
        string? url,
        string? importOrigin,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await ExecuteAsync(async (connection, token) =>
        {
            await using (var update = connection.Command("""
                UPDATE sources SET name = $name, url = $url WHERE id = $id;
                """).Bind("$name", name.Trim())
                .Bind("$url", string.IsNullOrWhiteSpace(url) ? string.Empty : url.Trim())
                .Bind("$id", id))
            {
                await update.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            await using var extension = connection.Command("""
                INSERT INTO windows_source_extensions (sourceId, importOrigin)
                VALUES ($id, $origin)
                ON CONFLICT(sourceId) DO UPDATE SET importOrigin = excluded.importOrigin;
                """).Bind("$id", id)
                .Bind("$origin", string.IsNullOrWhiteSpace(importOrigin) ? null : importOrigin.Trim());
            await extension.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task SaveEpgConfigAsync(
        long id,
        bool enabled,
        int refreshHours,
        bool useLogos,
        CancellationToken ct = default)
    {
        await ExecuteAsync(async (connection, token) =>
        {
            await using var command = connection.Command("""
                INSERT INTO windows_source_epg_extensions (sourceId, epgEnabled, epgRefreshHours, epgUseLogos)
                VALUES ($id, $enabled, $hours, $logos)
                ON CONFLICT(sourceId) DO UPDATE SET
                    epgEnabled = excluded.epgEnabled,
                    epgRefreshHours = excluded.epgRefreshHours,
                    epgUseLogos = excluded.epgUseLogos;
                """).Bind("$id", id)
                .Bind("$enabled", enabled ? 1 : 0)
                .Bind("$hours", Math.Clamp(refreshHours, 1, 720))
                .Bind("$logos", useLogos ? 1 : 0);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task SaveProviderConfigAsync(
        long id,
        string? username,
        string? password,
        string? userAgent,
        string? referer,
        bool preferHls,
        int catchupDays,
        bool catchupPreferHls,
        string? serverTimeZone,
        int giveUpMs,
        CancellationToken ct = default)
    {
        var clampedGiveUpMs = Math.Clamp(giveUpMs, 0, 600_000);
        var clampedDays = Math.Clamp(catchupDays, 0, 30);
        await ExecuteAsync(async (connection, token) =>
        {
            await using (var update = connection.Command("""
                UPDATE sources
                   SET username = $user, password = $pass, userAgent = $ua, httpReferer = $referer,
                       preferHls = $hls, catchupPreferHls = $catchupHls, serverTimeZone = $zone,
                       liveTuneTimeoutSecs = $giveupSecs
                 WHERE id = $id;
                """).Bind("$user", NullIfBlank(username))
                .Bind("$pass", password is null or "" ? null : password)
                .Bind("$ua", NullIfBlank(userAgent))
                .Bind("$referer", NullIfBlank(referer))
                .Bind("$hls", preferHls ? 1 : 0)
                .Bind("$catchupHls", catchupPreferHls ? 1 : 0)
                .Bind("$zone", NullIfBlank(serverTimeZone))
                .Bind("$giveupSecs", CatalogConversions.GiveUpMsToLiveTuneTimeoutSecs(clampedGiveUpMs))
                .Bind("$id", id))
            {
                await update.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            await using var extension = connection.Command("""
                INSERT INTO windows_source_extensions (sourceId, catchupDays, originalGiveUpMs)
                VALUES ($id, $days, $giveup)
                ON CONFLICT(sourceId) DO UPDATE SET
                    catchupDays = excluded.catchupDays,
                    originalGiveUpMs = excluded.originalGiveUpMs;
                """).Bind("$id", id).Bind("$days", clampedDays).Bind("$giveup", clampedGiveUpMs);
            await extension.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task SaveScopeAsync(
        long id,
        bool syncLive,
        bool syncMovies,
        bool syncSeries,
        CancellationToken ct = default)
    {
        await ExecuteAsync(async (connection, token) =>
        {
            await using var command = connection.Command("""
                UPDATE sources SET syncLive = $live, syncMovies = $movies, syncSeries = $series WHERE id = $id;
                """).Bind("$live", syncLive ? 1 : 0)
                .Bind("$movies", syncMovies ? 1 : 0)
                .Bind("$series", syncSeries ? 1 : 0)
                .Bind("$id", id);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task SetEpgStatusAsync(long id, EpgSyncStatus status, CancellationToken ct = default)
    {
        await ExecuteAsync(async (connection, token) =>
        {
            await using var command = connection.Command("""
                INSERT INTO windows_source_epg_extensions (sourceId, epgStatus)
                VALUES ($id, $status)
                ON CONFLICT(sourceId) DO UPDATE SET epgStatus = excluded.epgStatus;
                """).Bind("$id", id).Bind("$status", (int)status);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task RecordEpgSyncAsync(
        long id,
        EpgSyncStatus status,
        int channels,
        int programmes,
        DateTimeOffset? syncedAt,
        CancellationToken ct = default)
    {
        await ExecuteAsync(async (connection, token) =>
        {
            await using var command = connection.Command("""
                INSERT INTO windows_source_epg_extensions (sourceId, epgStatus, epgChannels, epgProgrammes, epgLastSyncMs)
                VALUES ($id, $status, $channels, $programmes, $synced)
                ON CONFLICT(sourceId) DO UPDATE SET
                    epgStatus = excluded.epgStatus,
                    epgChannels = excluded.epgChannels,
                    epgProgrammes = excluded.epgProgrammes,
                    epgLastSyncMs = COALESCE(excluded.epgLastSyncMs, windows_source_epg_extensions.epgLastSyncMs);
                """).Bind("$id", id)
                .Bind("$status", (int)status)
                .Bind("$channels", Math.Max(0, channels))
                .Bind("$programmes", Math.Max(0, programmes))
                .Bind("$synced", syncedAt?.ToUnixTimeMilliseconds());
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task UpdateEpgLogosAsync(
        long id,
        IReadOnlyDictionary<string, string> logosByChannelKey,
        CancellationToken ct = default)
    {
        if (logosByChannelKey.Count == 0)
        {
            return;
        }

        await ExecuteAsync(async (connection, token) =>
        {
            await using var command = connection.Command("""
                UPDATE channels
                   SET logoUrl = $logo
                 WHERE sourceId = $source
                   AND (epgChannelId = $key
                        OR ((epgChannelId IS NULL OR epgChannelId = '')
                            AND instr(remoteId, '#') > 0
                            AND substr(remoteId, 1, instr(remoteId, '#') - 1) = $key));
                """).Bind("$source", id);
            var key = command.Parameters.Add("$key", SqliteType.Text);
            var logo = command.Parameters.Add("$logo", SqliteType.Text);
            foreach (var (channelKey, url) in logosByChannelKey)
            {
                key.Value = channelKey;
                logo.Value = url;
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    private async Task ExecuteAsync(
        Func<SqliteConnection, CancellationToken, Task> body,
        CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, body, ct).ConfigureAwait(false);
    }

    private static Source Read(SqliteDataReader reader)
    {
        var status = reader.GetInt32(10);
        var originalGiveUpMs = reader.IsDBNull(21) ? (int?)null : reader.GetInt32(21);
        var liveTuneTimeoutSecs = reader.IsDBNull(22) ? (int?)null : reader.GetInt32(22);
        var url = reader.GetString(3);
        return new Source(
            reader.GetInt64(0),
            reader.GetString(1),
            KindOf(reader.GetString(2), reader.IsDBNull(26) ? null : reader.GetString(26)),
            string.IsNullOrEmpty(url) ? null : url,
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetInt32(6) != 0,
            Math.Clamp(reader.GetInt32(7), 1, 720),
            reader.GetInt32(8) != 0,
            reader.IsDBNull(9) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)),
            Enum.IsDefined(typeof(EpgSyncStatus), status) ? (EpgSyncStatus)status : EpgSyncStatus.NotSynced,
            reader.GetInt32(11),
            reader.GetInt32(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetString(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.IsDBNull(16) ? null : reader.GetString(16),
            reader.GetInt32(17) != 0,
            Math.Clamp(reader.GetInt32(18), 0, 30),
            reader.GetInt32(19) != 0,
            reader.IsDBNull(20) ? null : reader.GetString(20),
            Math.Clamp(originalGiveUpMs ?? CatalogConversions.LiveTuneTimeoutSecsToGiveUpMs(liveTuneTimeoutSecs), 0, 600_000),
            reader.GetInt32(23) != 0,
            reader.GetInt32(24) != 0,
            reader.GetInt32(25) != 0);
    }

    private static string KindOf(string roomType, string? originalKind)
    {
        if (!string.IsNullOrWhiteSpace(originalKind))
        {
            return originalKind;
        }

        return roomType switch
        {
            "XTREAM" => "xtream",
            "STALKER" => "stalker",
            "LOCAL_BACKUP" => "local_backup",
            _ => "m3u",
        };
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
