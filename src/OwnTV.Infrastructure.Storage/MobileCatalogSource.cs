using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Mobile-parity Catalog sources on <see cref="MobileDatabase" />. Source + profile links are
/// written explicitly; this class can be called inside one outer <see cref="MobileTransactions" />
/// transaction with <see cref="MobileCatalogImportSession" />, VOD and EPG for all-or-nothing
/// Catalog replacement. Legacy <c>StorageDatabase</c> is not used.
/// </summary>
public sealed class MobileCatalogSource(MobileDatabase database)
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<CatalogSourceWriteResult> EnsureSourceWithStatusAsync(
        CatalogSourceDescriptor descriptor,
        CancellationToken ct = default,
        SqliteConnection? connection = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Kind);

        if (connection is not null)
        {
            return await EnsureSourceAsync(connection, descriptor, ct).ConfigureAwait(false);
        }

        await using var ownedConnection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await EnsureSourceAsync(ownedConnection, descriptor, ct).ConfigureAwait(false);
    }

    public async Task<OwnTV.Core.Domain.Source> EnsureSourceAsync(
        CatalogSourceDescriptor descriptor,
        CancellationToken ct = default) =>
        (await EnsureSourceWithStatusAsync(descriptor, ct).ConfigureAwait(false)).Source;

    public async Task<long?> FindXtreamSourceIdAsync(string url, string? username, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var find = connection.Command("""
            SELECT id FROM sources
            WHERE type = 'XTREAM'
              AND url = $url
              AND (($user IS NULL AND username IS NULL) OR username = $user)
            ORDER BY id
            LIMIT 1;
            """).Bind("$url", url).Bind("$user", username);
        var id = await find.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return id is null or DBNull ? null : Convert.ToInt64(id, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Links a source to a profile. Caller decides whether one/all profiles; INSERT OR IGNORE.</summary>
    public async Task LinkProfileAsync(long profileId, long sourceId, CancellationToken ct = default, SqliteConnection? connection = null)
    {
        if (connection is not null)
        {
            await LinkProfileCoreAsync(connection, profileId, sourceId, ct).ConfigureAwait(false);
            return;
        }

        await using var ownedConnection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await LinkProfileCoreAsync(ownedConnection, profileId, sourceId, ct).ConfigureAwait(false);
    }

    private static async Task LinkProfileCoreAsync(SqliteConnection connection, long profileId, long sourceId, CancellationToken ct)
    {
        await using var command = connection.Command("""
            INSERT OR IGNORE INTO profile_source (`profileId`, `sourceId`) VALUES ($profileId, $sourceId)
            """).Bind("$profileId", profileId).Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<CatalogSourceWriteResult> EnsureSourceAsync(
        SqliteConnection connection,
        CatalogSourceDescriptor descriptor,
        CancellationToken ct)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sourceType = CatalogConversions.SourceType(descriptor.Kind, out var originalKindRequired);
        var originalKind = originalKindRequired ? descriptor.Kind : null;

        await using (var find = connection.Command("""
            SELECT id, windows_source_extensions.importOrigin AS importOrigin
            FROM sources
            LEFT JOIN windows_source_extensions ON windows_source_extensions.sourceId = sources.id
            WHERE type = $type
              AND (($url IS NOT NULL AND url = $url)
                   OR ($url IS NULL AND name = $name AND url = ''))
              AND (($user IS NULL AND username IS NULL) OR username = $user)
            ORDER BY id
            LIMIT 1;
            """)
            .Bind("$type", sourceType)
            .Bind("$url", descriptor.Url)
            .Bind("$name", descriptor.Name)
            .Bind("$user", descriptor.Username))
        await using (var reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                var origin = reader.GetNullableString(1);
                await reader.DisposeAsync().ConfigureAwait(false);

                var resolvedOrigin = string.IsNullOrWhiteSpace(descriptor.ImportOrigin) ? origin : descriptor.ImportOrigin;
                if (descriptor.PreserveProviderConfig)
                {
                    await using var update = connection.Command("""
                        UPDATE sources SET name = $name, url = $url WHERE id = $id;
                        """)
                        .Bind("$name", descriptor.Name)
                        .Bind("$url", descriptor.Url ?? string.Empty)
                        .Bind("$id", id); // updated_at_ms maps to windows_source_extensions; lastSyncAt untouched.
                    await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await using var update = connection.Command("""
                        UPDATE sources SET name = $name, url = $url, username = $user, password = $pass,
                            userAgent = $ua, httpReferer = $referer, preferHls = $hls,
                            catchupPreferHls = $catchupHls, serverTimeZone = $zone,
                            liveTuneTimeoutSecs = $giveupSecs
                        WHERE id = $id;
                        """)
                        .Bind("$name", descriptor.Name)
                        .Bind("$url", descriptor.Url ?? string.Empty)
                        .Bind("$user", descriptor.Username)
                        .Bind("$pass", descriptor.Password)
                        .Bind("$ua", descriptor.UserAgent)
                        .Bind("$referer", descriptor.Referer)
                        .Bind("$hls", descriptor.PreferHls)
                        .Bind("$catchupHls", descriptor.CatchupPreferHls)
                        .Bind("$zone", descriptor.ServerTimeZone)
                        .Bind("$giveupSecs", CatalogConversions.GiveUpMsToLiveTuneTimeoutSecs(Math.Clamp(descriptor.GiveUpMs, 0, 600_000)))
                        .Bind("$id", id);
                    await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                    await UpsertSourceExtensionAsync(
                        connection,
                        id,
                        resolvedOrigin,
                        nowMs,
                        originalKind,
                        descriptor.Url is null,
                        Math.Clamp(descriptor.CatchupDays, 0, 30),
                        Math.Clamp(descriptor.GiveUpMs, 0, 600_000),
                        preserveCatchupDays: false,
                        ct).ConfigureAwait(false);
                }

                if (descriptor.PreserveProviderConfig)
                {
                    await UpsertSourceExtensionAsync(
                        connection,
                        id,
                        resolvedOrigin,
                        nowMs,
                        originalKind,
                        descriptor.Url is null,
                        incomingCatchupDays: 0,
                        incomingOriginalGiveUpMs: 0,
                        preserveCatchupDays: true,
                        ct).ConfigureAwait(false);
                }

                return new CatalogSourceWriteResult(
                    ProviderSource(id, descriptor, nowMs, resolvedOrigin),
                    Created: false);
            }
        }

        var insertDescriptor = descriptor with
        {
            Name = await UniqueNameAsync(connection, descriptor.Name, ct).ConfigureAwait(false),
        };

        await using var insert = connection.Command("""
            INSERT INTO sources (
                name, type, url, createdAt, username, password, userAgent, httpReferer, preferHls,
                catchupPreferHls, serverTimeZone, liveTuneTimeoutSecs, syncLive, syncMovies, syncSeries,
                hlsSupported, livePrerollSecs, liveLatencyCustomSecs, maxConnections, maxConnectionsProbedAt)
            VALUES (
                $name, $type, $url, $now, $user, $pass, $ua, $referer, $hls, $catchupHls, $zone, $giveupSecs,
                $syncLive, $syncMovies, $syncSeries, 0, -1, -1, 0, 0)
            RETURNING id;
            """)
            .Bind("$name", insertDescriptor.Name)
            .Bind("$type", sourceType)
            .Bind("$url", insertDescriptor.Url ?? string.Empty)
            .Bind("$now", nowMs)
            .Bind("$user", insertDescriptor.Username)
            .Bind("$pass", insertDescriptor.Password)
            .Bind("$ua", insertDescriptor.UserAgent)
            .Bind("$referer", insertDescriptor.Referer)
            .Bind("$hls", insertDescriptor.PreferHls)
            .Bind("$catchupHls", insertDescriptor.CatchupPreferHls)
            .Bind("$zone", insertDescriptor.ServerTimeZone)
            .Bind("$giveupSecs", CatalogConversions.GiveUpMsToLiveTuneTimeoutSecs(Math.Clamp(insertDescriptor.GiveUpMs, 0, 600_000)))
            .Bind("$syncLive", insertDescriptor.SyncLive)
            .Bind("$syncMovies", insertDescriptor.SyncMovies)
            .Bind("$syncSeries", insertDescriptor.SyncSeries);

        var created = await insert.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var newId = Convert.ToInt64(created, System.Globalization.CultureInfo.InvariantCulture);
        await UpsertSourceExtensionAsync(
            connection,
            newId,
            insertDescriptor.ImportOrigin,
            nowMs,
            originalKind,
            insertDescriptor.Url is null,
            Math.Clamp(insertDescriptor.CatchupDays, 0, 30),
            Math.Clamp(insertDescriptor.GiveUpMs, 0, 600_000),
            preserveCatchupDays: false,
            ct).ConfigureAwait(false);

        return new CatalogSourceWriteResult(
            ProviderSource(newId, insertDescriptor, nowMs, insertDescriptor.ImportOrigin),
            Created: true);
    }

    private static async Task UpsertSourceExtensionAsync(
        SqliteConnection connection,
        long sourceId,
        string? importOrigin,
        long updatedAtMs,
        string? originalKind,
        bool urlWasNull,
        int incomingCatchupDays,
        int incomingOriginalGiveUpMs,
        bool preserveCatchupDays,
        CancellationToken ct)
    {
        // Writes extension only; Room sources is already handled. preserveCatchupDays keeps existing
        // catchupDays/originalGiveUpMs while still refreshing source bookkeeping + kind/url flags.
        if (preserveCatchupDays)
        {
            await using var preserve = connection.Command("""
                INSERT INTO windows_source_extensions (
                    sourceId, importOrigin, updatedAtMs, originalKind, urlWasNull, catchupDays, originalGiveUpMs)
                VALUES ($sourceId, $importOrigin, $updatedAtMs, $originalKind, $urlWasNull, 0, NULL)
                ON CONFLICT(sourceId) DO UPDATE SET
                    importOrigin = excluded.importOrigin,
                    updatedAtMs = excluded.updatedAtMs,
                    originalKind = COALESCE(excluded.originalKind, windows_source_extensions.originalKind),
                    urlWasNull = excluded.urlWasNull
                """)
                .Bind("$sourceId", sourceId)
                .Bind("$importOrigin", importOrigin)
                .Bind("$updatedAtMs", updatedAtMs)
                .Bind("$originalKind", originalKind)
                .Bind("$urlWasNull", urlWasNull);
            await preserve.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return;
        }

        await using var command = connection.Command("""
            INSERT INTO windows_source_extensions (
                sourceId, importOrigin, updatedAtMs, originalKind, urlWasNull, catchupDays, originalGiveUpMs)
            VALUES ($sourceId, $importOrigin, $updatedAtMs, $originalKind, $urlWasNull, $catchupDays, $originalGiveUpMs)
            ON CONFLICT(sourceId) DO UPDATE SET
                importOrigin = excluded.importOrigin,
                updatedAtMs = excluded.updatedAtMs,
                originalKind = excluded.originalKind,
                urlWasNull = excluded.urlWasNull,
                catchupDays = excluded.catchupDays,
                originalGiveUpMs = excluded.originalGiveUpMs
            """)
            .Bind("$sourceId", sourceId)
            .Bind("$importOrigin", importOrigin)
            .Bind("$updatedAtMs", updatedAtMs)
            .Bind("$originalKind", originalKind)
            .Bind("$urlWasNull", urlWasNull)
            .Bind("$catchupDays", incomingCatchupDays)
            .Bind("$originalGiveUpMs", incomingOriginalGiveUpMs);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<string> UniqueNameAsync(SqliteConnection connection, string name, CancellationToken ct)
    {
        var trimmed = name.Trim();
        await using var command = connection.Command("SELECT name FROM sources;");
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
