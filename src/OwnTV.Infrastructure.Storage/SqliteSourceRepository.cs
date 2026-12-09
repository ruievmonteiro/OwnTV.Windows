using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

public sealed class SqliteSourceRepository(StorageDatabase database) : ISourceRepository
{
    private const string SelectColumns =
        "id, name, kind, url, updated_at_ms, import_origin, " +
        "epg_enabled, epg_refresh_hours, epg_use_logos, epg_last_sync_ms, " +
        "epg_status, epg_channels, epg_programmes, username, password, " +
        "user_agent, referer, prefer_hls, catchup_days, catchup_prefer_hls, " +
        "server_time_zone, give_up_ms, sync_live, sync_movies, sync_series";

    private readonly StorageDatabase _database = database;

    public async Task<IReadOnlyList<Source>> ListAsync(CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM sources ORDER BY name, id;";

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
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM sources WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);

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
        await ExecuteAsync(
            """
            UPDATE sources
               SET name = $name,
                   url = $url,
                   import_origin = $origin
             WHERE id = $id;
            """,
            command =>
            {
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$name", name.Trim());
                command.Parameters.AddWithValue("$url", string.IsNullOrWhiteSpace(url) ? DBNull.Value : (object)url.Trim());
                command.Parameters.AddWithValue("$origin",
                    string.IsNullOrWhiteSpace(importOrigin) ? DBNull.Value : (object)importOrigin.Trim());
            },
            ct).ConfigureAwait(false);
    }

    public async Task SaveEpgConfigAsync(
        long id,
        bool enabled,
        int refreshHours,
        bool useLogos,
        CancellationToken ct = default)
    {
        await ExecuteAsync(
            """
            UPDATE sources
               SET epg_enabled = $enabled,
                   epg_refresh_hours = $hours,
                   epg_use_logos = $logos
             WHERE id = $id;
            """,
            command =>
            {
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
                command.Parameters.AddWithValue("$hours", Math.Clamp(refreshHours, 1, 720));
                command.Parameters.AddWithValue("$logos", useLogos ? 1 : 0);
            },
            ct).ConfigureAwait(false);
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
        await ExecuteAsync(
            """
            UPDATE sources
               SET username = $user,
                   password = $pass,
                   user_agent = $ua,
                   referer = $referer,
                   prefer_hls = $hls,
                   catchup_days = $days,
                   catchup_prefer_hls = $catchupHls,
                   server_time_zone = $zone,
                   give_up_ms = $giveup
             WHERE id = $id;
            """,
            command =>
            {
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$user", (object?)NullIfBlank(username) ?? DBNull.Value);
                command.Parameters.AddWithValue("$pass", password is null or "" ? DBNull.Value : (object)password);
                command.Parameters.AddWithValue("$ua", (object?)NullIfBlank(userAgent) ?? DBNull.Value);
                command.Parameters.AddWithValue("$referer", (object?)NullIfBlank(referer) ?? DBNull.Value);
                command.Parameters.AddWithValue("$hls", preferHls ? 1 : 0);
                command.Parameters.AddWithValue("$days", Math.Clamp(catchupDays, 0, 30));
                command.Parameters.AddWithValue("$catchupHls", catchupPreferHls ? 1 : 0);
                command.Parameters.AddWithValue("$zone", (object?)NullIfBlank(serverTimeZone) ?? DBNull.Value);
                command.Parameters.AddWithValue("$giveup", Math.Clamp(giveUpMs, 0, 600_000));
            },
            ct).ConfigureAwait(false);
    }

    public async Task SaveScopeAsync(
        long id,
        bool syncLive,
        bool syncMovies,
        bool syncSeries,
        CancellationToken ct = default)
    {
        await ExecuteAsync(
            """
            UPDATE sources
               SET sync_live = $live, sync_movies = $movies, sync_series = $series
             WHERE id = $id;
            """,
            command =>
            {
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$live", syncLive ? 1 : 0);
                command.Parameters.AddWithValue("$movies", syncMovies ? 1 : 0);
                command.Parameters.AddWithValue("$series", syncSeries ? 1 : 0);
            },
            ct).ConfigureAwait(false);
    }

    public async Task SetEpgStatusAsync(long id, EpgSyncStatus status, CancellationToken ct = default)
    {
        await ExecuteAsync(
            "UPDATE sources SET epg_status = $status WHERE id = $id;",
            command =>
            {
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$status", (int)status);
            },
            ct).ConfigureAwait(false);
    }

    public async Task RecordEpgSyncAsync(
        long id,
        EpgSyncStatus status,
        int channels,
        int programmes,
        DateTimeOffset? syncedAt,
        CancellationToken ct = default)
    {
        await ExecuteAsync(
            """
            UPDATE sources
               SET epg_status = $status,
                   epg_channels = $channels,
                   epg_programmes = $programmes,
                   epg_last_sync_ms = COALESCE($synced, epg_last_sync_ms)
             WHERE id = $id;
            """,
            command =>
            {
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$status", (int)status);
                command.Parameters.AddWithValue("$channels", Math.Max(0, channels));
                command.Parameters.AddWithValue("$programmes", Math.Max(0, programmes));
                command.Parameters.AddWithValue(
                    "$synced",
                    syncedAt is null
                        ? DBNull.Value
                        : (object)syncedAt.Value.ToUnixTimeMilliseconds());
            },
            ct).ConfigureAwait(false);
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

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (Microsoft.Data.Sqlite.SqliteTransaction)
            await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE channels
               SET logo_url = $logo
             WHERE source_id = $source
               AND instr(native_id, '#') > 0
               AND substr(native_id, 1, instr(native_id, '#') - 1) = $key;
            """;
        var source = command.Parameters.Add("$source", Microsoft.Data.Sqlite.SqliteType.Integer);
        var key = command.Parameters.Add("$key", Microsoft.Data.Sqlite.SqliteType.Text);
        var logo = command.Parameters.Add("$logo", Microsoft.Data.Sqlite.SqliteType.Text);
        source.Value = id;
        foreach (var (channelKey, url) in logosByChannelKey)
        {
            key.Value = channelKey;
            logo.Value = url;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task ExecuteAsync(
        string sql,
        Action<Microsoft.Data.Sqlite.SqliteCommand> configure,
        CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        configure(command);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static Source Read(Microsoft.Data.Sqlite.SqliteDataReader reader)
    {
        var status = reader.GetInt32(10);
        return new Source(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetInt32(6) != 0,
            Math.Clamp(reader.GetInt32(7), 1, 720),
            reader.GetInt32(8) != 0,
            reader.IsDBNull(9)
                ? null
                : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)),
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
            Math.Clamp(reader.GetInt32(21), 0, 600_000),
            reader.GetInt32(22) != 0,
            reader.GetInt32(23) != 0,
            reader.GetInt32(24) != 0);
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
