using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Storage;

public sealed record CatalogSourceDescriptor(
    string Name,
    string Kind,
    string? Url,
    string? ImportOrigin = null,
    string? Username = null,
    string? Password = null,
    string? UserAgent = null,
    string? Referer = null,
    bool PreferHls = false,
    int CatchupDays = 0,
    bool CatchupPreferHls = false,
    string? ServerTimeZone = null,
    int GiveUpMs = 0,
    bool PreserveProviderConfig = false,
    bool SyncLive = true,
    bool SyncMovies = true,
    bool SyncSeries = true);

public sealed record CatalogSourceWriteResult(OwnTV.Core.Domain.Source Source, bool Created);

public sealed record CatalogChannelDraft(
    string NativeId,
    string Name,
    string CategoryName,
    string StreamUrl,
    string? LogoUrl,
    bool IsRadio,
    string? SortKey = null,
    bool Catchup = false,
    int CatchupDays = 0,
    string? CatchupSource = null,
    string? CatchupType = null,
    int CatchupCorrectionMin = 0,
    string? EpgChannelId = null,
    string? DirectSource = null,
    string? DrmScheme = null,
    string? HttpHeaders = null,
    string? DrmConfig = null,
    string? ManifestType = null,
    int? Number = null,
    int? SortOrder = null,
    long? VersionMs = null,
    bool Deleted = false,
    string? CategoryRemoteId = null,
    int? CategorySortOrder = null);

/// <summary>
/// Write side of the catalog. The importer owns parsing; this type owns SQL,
/// batching and the transaction around a full playlist import.
/// </summary>
public sealed class CatalogWriter(StorageDatabase database)
{
    private readonly StorageDatabase _database = database;

    public async Task<OwnTV.Core.Domain.Source> EnsureSourceAsync(
        CatalogSourceDescriptor descriptor,
        CancellationToken ct = default)
    {
        return (await EnsureSourceWithStatusAsync(descriptor, ct).ConfigureAwait(false)).Source;
    }

    /// <summary>Finds the existing Xtream row using the same identity rules as <see cref="EnsureSourceAsync"/>.</summary>
    public async Task<long?> FindXtreamSourceIdAsync(
        string url,
        string? username,
        CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var find = connection.CreateCommand();
        find.CommandText = """
            SELECT id FROM sources
            WHERE kind = 'xtream'
              AND url = $url
              AND (($user IS NULL AND username IS NULL) OR username = $user)
            ORDER BY id
            LIMIT 1;
            """;
        find.Parameters.AddWithValue("$url", url);
        find.Parameters.AddWithValue("$user", (object?)username ?? DBNull.Value);
        var id = await find.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return id is null or DBNull ? null : Convert.ToInt64(id, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Same as <see cref="EnsureSourceAsync"/> and reports whether the row was inserted.</summary>
    public async Task<CatalogSourceWriteResult> EnsureSourceWithStatusAsync(
        CatalogSourceDescriptor descriptor,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Kind);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await EnsureSourceAsync(connection, descriptor, ct).ConfigureAwait(false);
    }

    public async Task<CatalogImportSession> BeginImportAsync(
        long sourceId,
        bool replaceExistingChannels,
        CancellationToken ct = default,
        ChannelNameCleanupSettings? cleanup = null)
    {
        var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        try
        {
            // Ownership of the transaction moves to the session.
            var transaction = connection.BeginTransaction();

            if (replaceExistingChannels)
            {
                await using var deleteChannels = connection.CreateCommand();
                deleteChannels.Transaction = transaction;
                deleteChannels.CommandText = "DELETE FROM channels WHERE source_id = $source;";
                deleteChannels.Parameters.AddWithValue("$source", sourceId);
                await deleteChannels.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                await using var deleteCategories = connection.CreateCommand();
                deleteCategories.Transaction = transaction;
                deleteCategories.CommandText = "DELETE FROM categories WHERE source_id = $source;";
                deleteCategories.Parameters.AddWithValue("$source", sourceId);
                await deleteCategories.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            return new CatalogImportSession(
                connection,
                transaction,
                sourceId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                cleanup);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Removes the whole local catalog in one transaction. Settings and EPG data are kept.</summary>
    public async Task<int> ClearAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await using var deleteChannels = connection.CreateCommand();
        deleteChannels.Transaction = transaction;
        deleteChannels.CommandText = "DELETE FROM channels;";
        var removed = await deleteChannels.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        foreach (var table in new[] { "categories", "sources" })
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM {table};";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return removed;
    }

    /// <summary>
    /// Deletes one source and everything imported from it. Profile state (favourites, history,
    /// progress, downloads) is kept, like the category regex filter.
    /// </summary>
    public async Task DeleteSourceAsync(long sourceId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        // vod_episodes and epg_programmes have no FK to sources, so remove them explicitly.
        // Channels go first to keep the categories foreign key happy.
        string[] deletes =
        [
            "DELETE FROM epg_programmes WHERE epg_source_id = $id;",
            "DELETE FROM vod_episodes WHERE source_id = $id;",
            "DELETE FROM channels WHERE source_id = $id;",
            "DELETE FROM categories WHERE source_id = $id;",
            "DELETE FROM vod_titles WHERE source_id = $id;",
            "DELETE FROM sources WHERE id = $id;",
        ];
        foreach (var sql in deletes)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", sourceId);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task<CatalogSourceWriteResult> EnsureSourceAsync(
        SqliteConnection connection,
        CatalogSourceDescriptor descriptor,
        CancellationToken ct)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await using (var find = connection.CreateCommand())
        {
            find.CommandText = """
                SELECT id, import_origin FROM sources
                WHERE kind = $kind
                  AND (($url IS NOT NULL AND url = $url) OR ($url IS NULL AND url IS NULL AND name = $name))
                  AND (($user IS NULL AND username IS NULL) OR username = $user)
                ORDER BY id
                LIMIT 1;
                """;
            find.Parameters.AddWithValue("$kind", descriptor.Kind);
            find.Parameters.AddWithValue("$url", (object?)descriptor.Url ?? DBNull.Value);
            find.Parameters.AddWithValue("$name", descriptor.Name);
            find.Parameters.AddWithValue("$user", (object?)descriptor.Username ?? DBNull.Value);

            await using var reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                var origin = reader.IsDBNull(1) ? null : reader.GetString(1);
                await reader.DisposeAsync().ConfigureAwait(false);

                var resolvedOrigin = string.IsNullOrWhiteSpace(descriptor.ImportOrigin)
                    ? origin
                    : descriptor.ImportOrigin;
                await using var update = connection.CreateCommand();
                if (descriptor.PreserveProviderConfig)
                {
                    update.CommandText = """
                        UPDATE sources SET name = $name, url = $url, updated_at_ms = $now,
                                           import_origin = $origin
                        WHERE id = $id;
                        """;
                    update.Parameters.AddWithValue("$name", descriptor.Name);
                    update.Parameters.AddWithValue("$kind", descriptor.Kind);
                    update.Parameters.AddWithValue("$url", (object?)descriptor.Url ?? DBNull.Value);
                    update.Parameters.AddWithValue("$now", nowMs);
                    update.Parameters.AddWithValue("$origin", (object?)resolvedOrigin ?? DBNull.Value);
                    update.Parameters.AddWithValue("$id", id);
                }
                else
                {
                    update.CommandText = """
                        UPDATE sources SET name = $name, url = $url, updated_at_ms = $now,
                                           import_origin = $origin, username = $user, password = $pass,
                                           user_agent = $ua, referer = $referer, prefer_hls = $hls,
                                           catchup_days = $days, catchup_prefer_hls = $catchupHls,
                                           server_time_zone = $zone, give_up_ms = $giveup
                        WHERE id = $id;
                        """;
                    AddProviderParameters(update, descriptor, nowMs, id, resolvedOrigin);
                }

                await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                return new CatalogSourceWriteResult(
                    ProviderSource(id, descriptor, nowMs, resolvedOrigin),
                    Created: false);
            }
        }

        var insertDescriptor = descriptor with
        {
            Name = await UniqueNameAsync(connection, descriptor.Name, ct).ConfigureAwait(false),
        };
        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO sources (
                name, kind, url, updated_at_ms, import_origin, username, password,
                user_agent, referer, prefer_hls, catchup_days, catchup_prefer_hls,
                server_time_zone, give_up_ms, sync_live, sync_movies, sync_series)
            VALUES (
                $name, $kind, $url, $now, $origin, $user, $pass,
                $ua, $referer, $hls, $days, $catchupHls, $zone, $giveup,
                $syncLive, $syncMovies, $syncSeries)
            RETURNING id;
            """;
        AddProviderParameters(insert, insertDescriptor, nowMs, null, descriptor.ImportOrigin);

        var created = await insert.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var newId = Convert.ToInt64(created, System.Globalization.CultureInfo.InvariantCulture);
        return new CatalogSourceWriteResult(
            ProviderSource(newId, insertDescriptor, nowMs, descriptor.ImportOrigin),
            Created: true);
    }

    /// <summary>Appends " 2", " 3", … when another source already carries the same name.</summary>
    private static async Task<string> UniqueNameAsync(
        SqliteConnection connection,
        string name,
        CancellationToken ct)
    {
        var trimmed = name.Trim();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sources;";

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            taken.Add(reader.GetString(0).Trim());
        }

        if (!taken.Contains(trimmed))
        {
            return trimmed;
        }

        var number = 2;
        while (taken.Contains($"{trimmed} {number}"))
        {
            number++;
        }

        return $"{trimmed} {number}";
    }

    private static void AddProviderParameters(
        SqliteCommand command,
        CatalogSourceDescriptor descriptor,
        long nowMs,
        long? id,
        string? origin)
    {
        command.Parameters.AddWithValue("$name", descriptor.Name);
        command.Parameters.AddWithValue("$kind", descriptor.Kind);
        command.Parameters.AddWithValue("$url", (object?)descriptor.Url ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", nowMs);
        command.Parameters.AddWithValue("$origin", (object?)origin ?? DBNull.Value);
        command.Parameters.AddWithValue("$user", (object?)descriptor.Username ?? DBNull.Value);
        command.Parameters.AddWithValue("$pass", (object?)descriptor.Password ?? DBNull.Value);
        command.Parameters.AddWithValue("$ua", (object?)descriptor.UserAgent ?? DBNull.Value);
        command.Parameters.AddWithValue("$referer", (object?)descriptor.Referer ?? DBNull.Value);
        command.Parameters.AddWithValue("$hls", descriptor.PreferHls ? 1 : 0);
        command.Parameters.AddWithValue("$days", Math.Clamp(descriptor.CatchupDays, 0, 30));
        command.Parameters.AddWithValue("$catchupHls", descriptor.CatchupPreferHls ? 1 : 0);
        command.Parameters.AddWithValue("$zone", (object?)descriptor.ServerTimeZone ?? DBNull.Value);
        command.Parameters.AddWithValue("$giveup", Math.Clamp(descriptor.GiveUpMs, 0, 600_000));
        command.Parameters.AddWithValue("$syncLive", descriptor.SyncLive ? 1 : 0);
        command.Parameters.AddWithValue("$syncMovies", descriptor.SyncMovies ? 1 : 0);
        command.Parameters.AddWithValue("$syncSeries", descriptor.SyncSeries ? 1 : 0);
        if (id.HasValue)
        {
            command.Parameters.AddWithValue("$id", id.Value);
        }
    }

    private static OwnTV.Core.Domain.Source ProviderSource(
        long id,
        CatalogSourceDescriptor descriptor,
        long nowMs,
        string? origin) =>
        new(
            id,
            descriptor.Name,
            descriptor.Kind,
            descriptor.Url,
            DateTimeOffset.FromUnixTimeMilliseconds(nowMs),
            origin,
            Username: descriptor.Username,
            Password: descriptor.Password,
            UserAgent: descriptor.UserAgent,
            Referer: descriptor.Referer,
            PreferHls: descriptor.PreferHls,
            CatchupDays: descriptor.CatchupDays,
            CatchupPreferHls: descriptor.CatchupPreferHls,
            ServerTimeZone: descriptor.ServerTimeZone,
            GiveUpMs: descriptor.GiveUpMs,
            SyncLive: descriptor.SyncLive,
            SyncMovies: descriptor.SyncMovies,
            SyncSeries: descriptor.SyncSeries);
}
