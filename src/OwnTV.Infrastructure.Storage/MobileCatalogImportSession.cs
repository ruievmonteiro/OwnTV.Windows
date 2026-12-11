using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Mobile-parity Live Catalog import session. It is deliberately **not** a nested transaction:
/// create it inside <see cref="MobileTransactions.RunAsync(SqliteConnection,Func{SqliteConnection,CancellationToken,Task},CancellationToken)" />
/// together with source + profile + VOD + EPG writes, or wrap it in one explicitly. On a failure
/// the caller's transaction rolls back everything; this class never commits independently.
/// </summary>
public sealed class MobileCatalogImportSession(
    SqliteConnection connection,
    long sourceId,
    long versionMs,
    ChannelNameCleanupSettings? cleanup = null)
{
    private readonly SqliteConnection _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    private readonly Dictionary<string, long> _categoryIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenChannelIds = new(StringComparer.Ordinal);
    private readonly ChannelNameCleanupSettings? _cleanup = cleanup;

    public long SourceId { get; } = sourceId;

    public int ChannelsWritten { get; private set; }

    public int CategoriesWritten => _categoryIds.Count;

    public async Task<bool> AddAsync(CatalogChannelDraft draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        if (!_seenChannelIds.Add(draft.NativeId))
        {
            return false;
        }

        var categoryId = await ResolveCategoryAsync(draft.CategoryName, draft.CategoryRemoteId, draft.CategorySortOrder, ct).ConfigureAwait(false);
        var providerName = draft.Name; // raw provider name; `name` itself may be cleaned.
        var name = ChannelNameCleanup.Clean(draft.Name, _cleanup);
        var nameSearch = CatalogConversions.NameSearch(name);
        var sortKey = draft.SortKey ?? CatalogConversions.LegacySortKey(name);
        var catchupDays = Math.Clamp(draft.CatchupDays, 0, 30);
        var contentEntity = new ChannelEntity
        {
            SourceId = SourceId,
            CategoryId = categoryId,
            Name = name,
            LogoUrl = draft.LogoUrl,
            StreamUrl = draft.StreamUrl,
            EpgChannelId = draft.EpgChannelId,
            RemoteId = draft.NativeId,
            Number = draft.Number,
            SortOrder = draft.SortOrder ?? ChannelsWritten,
            Catchup = draft.Catchup,
            CatchupDays = catchupDays,
            CatchupSource = draft.CatchupSource,
            CatchupType = draft.CatchupType,
            CatchupCorrectionMin = draft.CatchupCorrectionMin,
            DirectSource = draft.DirectSource,
            HttpHeaders = draft.HttpHeaders,
            DrmConfig = draft.DrmConfig,
            ManifestType = draft.ManifestType,
            ProviderName = providerName,
        };
        var contentHash = MobileContentHash.Channel(contentEntity);

        await using (var find = _connection.Command("""
            SELECT channels.id,
                   COALESCE(windows_channel_extensions.versionMs, 0) AS versionMs
            FROM channels
            LEFT JOIN windows_channel_extensions ON windows_channel_extensions.channelId = channels.id
            WHERE channels.sourceId = $source AND channels.remoteId = $remote
            LIMIT 1;
            """).Bind("$source", SourceId).Bind("$remote", draft.NativeId))
        await using (var reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var existingId = reader.GetInt64(0);
                var existingVersionMs = reader.GetInt64(1);
                await reader.DisposeAsync().ConfigureAwait(false);
                if (existingVersionMs > versionMs)
                {
                    ChannelsWritten++; // match legacy _written counting attempted adds, not DB changes.
                    return true;
                }

                await UpdateChannelAsync(
                    existingId,
                    categoryId,
                    name,
                    nameSearch,
                    sortKey,
                    contentHash,
                    providerName,
                    draft,
                    catchupDays,
                    ct).ConfigureAwait(false);
                ChannelsWritten++;
                return true;
            }
        }

        long channelId;
        await using (var insert = _connection.Command("""
            INSERT INTO channels (
                sourceId, categoryId, name, logoUrl, streamUrl, epgChannelId, remoteId, sortOrder,
                catchup, catchupDays, catchupSource, catchupType, catchupCorrectionMin, directSource,
                contentHash, nameKey, providerName, httpHeaders, drmConfig, manifestType, number)
            VALUES (
                $source, $category, $name, $logo, $url, $epgId, $remote, $sortOrder,
                $catchup, $catchupDays, $catchupSource, $catchupType, $catchupCorrection, $direct,
                $contentHash, $nameKey, $providerName, $httpHeaders, $drmConfig, $manifestType, $number)
            RETURNING id;
            """)
            .Bind("$source", SourceId)
            .Bind("$category", categoryId)
            .Bind("$name", name)
            .Bind("$logo", draft.LogoUrl)
            .Bind("$url", draft.StreamUrl)
            .Bind("$epgId", draft.EpgChannelId)
            .Bind("$remote", draft.NativeId)
            .Bind("$sortOrder", draft.SortOrder ?? ChannelsWritten)
            .Bind("$catchup", draft.Catchup)
            .Bind("$catchupDays", catchupDays)
            .Bind("$catchupSource", draft.CatchupSource)
            .Bind("$catchupType", draft.CatchupType)
            .Bind("$catchupCorrection", draft.CatchupCorrectionMin)
            .Bind("$direct", draft.DirectSource)
            .Bind("$contentHash", contentHash)
            .Bind("$nameKey", contentEntity.NameKey)
            .Bind("$providerName", providerName)
            .Bind("$httpHeaders", draft.HttpHeaders)
            .Bind("$drmConfig", draft.DrmConfig)
            .Bind("$manifestType", draft.ManifestType)
            .Bind("$number", draft.Number))
        {
            var id = await insert.ExecuteScalarAsync(ct).ConfigureAwait(false);
            channelId = Convert.ToInt64(id, System.Globalization.CultureInfo.InvariantCulture);
        }

        await UpsertExtensionAsync(
            channelId,
            nameSearch,
            sortKey,
            draft.IsRadio,
            draft.VersionMs ?? versionMs,
            draft.DrmScheme,
            draft.Deleted,
            ct).ConfigureAwait(false);
        ChannelsWritten++;
        return true;
    }

    private async Task UpdateChannelAsync(
        long id,
        long categoryId,
        string name,
        string nameSearch,
        string sortKey,
        int contentHash,
        string providerName,
        CatalogChannelDraft draft,
        int catchupDays,
        CancellationToken ct)
    {
        await using (var update = _connection.Command("""
            UPDATE channels SET
                categoryId = $category, name = $name, logoUrl = $logo, streamUrl = $url,
                epgChannelId = $epgId, sortOrder = $sortOrder, catchup = $catchup,
                catchupDays = $catchupDays, catchupSource = $catchupSource, catchupType = $catchupType,
                catchupCorrectionMin = $catchupCorrection, directSource = $direct,
                contentHash = $contentHash, nameKey = $nameKey, providerName = $providerName,
                httpHeaders = $httpHeaders, drmConfig = $drmConfig, manifestType = $manifestType, number = $number
            WHERE id = $id;
            """)
            .Bind("$category", categoryId)
            .Bind("$name", name)
            .Bind("$logo", draft.LogoUrl)
            .Bind("$url", draft.StreamUrl)
            .Bind("$epgId", draft.EpgChannelId)
            .Bind("$sortOrder", draft.SortOrder ?? ChannelsWritten)
            .Bind("$catchup", draft.Catchup)
            .Bind("$catchupDays", catchupDays)
            .Bind("$catchupSource", draft.CatchupSource)
            .Bind("$catchupType", draft.CatchupType)
            .Bind("$catchupCorrection", draft.CatchupCorrectionMin)
            .Bind("$direct", draft.DirectSource)
            .Bind("$contentHash", contentHash)
            .Bind("$nameKey", CatalogConversions.NameKey(name))
            .Bind("$providerName", providerName)
            .Bind("$httpHeaders", draft.HttpHeaders)
            .Bind("$drmConfig", draft.DrmConfig)
            .Bind("$manifestType", draft.ManifestType)
            .Bind("$number", draft.Number)
            .Bind("$id", id))
        {
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await UpsertExtensionAsync(
            id,
            nameSearch,
            sortKey,
            draft.IsRadio,
            draft.VersionMs ?? versionMs,
            draft.DrmScheme,
            draft.Deleted,
            ct).ConfigureAwait(false);
    }

    private async Task UpsertExtensionAsync(
        long channelId,
        string nameSearch,
        string sortKey,
        bool isRadio,
        long version,
        string? drmScheme,
        bool deleted,
        CancellationToken ct)
    {
        await using var command = _connection.Command("""
            INSERT INTO windows_channel_extensions (
                channelId, nameSearch, sortKey, isRadio, versionMs, versionDevice, deleted, drmScheme)
            VALUES ($id, $nameSearch, $sortKey, $isRadio, $versionMs, '', $deleted, $drmScheme)
            ON CONFLICT(channelId) DO UPDATE SET
                nameSearch = excluded.nameSearch,
                sortKey = excluded.sortKey,
                isRadio = excluded.isRadio,
                versionMs = excluded.versionMs,
                deleted = excluded.deleted,
                drmScheme = excluded.drmScheme;
            """)
            .Bind("$id", channelId)
            .Bind("$nameSearch", nameSearch)
            .Bind("$sortKey", sortKey)
            .Bind("$isRadio", isRadio)
            .Bind("$versionMs", version)
            .Bind("$deleted", deleted)
            .Bind("$drmScheme", drmScheme);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<long> ResolveCategoryAsync(string name, string? remoteId, int? sortOrder, CancellationToken ct)
    {
        var key = string.IsNullOrWhiteSpace(name) ? "Sem categoria" : name.Trim();
        var remoteKey = string.IsNullOrWhiteSpace(remoteId) ? key : remoteId.Trim();
        var cacheKey = key + "\n" + remoteKey;
        if (_categoryIds.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        async Task<long?> FindAsync()
        {
            await using var select = _connection.Command("""
                SELECT id FROM categories
                WHERE sourceId = $source AND mediaType = 'LIVE'
                  AND (remoteId = $remote OR name = $name OR remoteId = $name)
                ORDER BY id
                LIMIT 1;
                """).Bind("$source", SourceId).Bind("$remote", remoteKey).Bind("$name", key);
            var existing = await select.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return existing is null or DBNull ? null : Convert.ToInt64(existing, System.Globalization.CultureInfo.InvariantCulture);
        }

        if (await FindAsync().ConfigureAwait(false) is { } existingId)
        {
            if (sortOrder is { } providerOrder)
            {
                await using var updateOrder = _connection.Command("UPDATE categories SET sortOrder = $sortOrder WHERE id = $id")
                    .Bind("$sortOrder", providerOrder).Bind("$id", existingId);
                await updateOrder.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            _categoryIds[cacheKey] = existingId;
            return existingId;
        }

        await using (var insert = _connection.Command("""
            INSERT INTO categories (sourceId, mediaType, name, remoteId, sortOrder)
            VALUES ($source, 'LIVE', $name, $remote, $sortOrder)
            ON CONFLICT(sourceId, mediaType, remoteId) DO NOTHING;
            """)
            .Bind("$source", SourceId)
            .Bind("$name", key)
            .Bind("$remote", remoteKey)
            .Bind("$sortOrder", sortOrder ?? _categoryIds.Count))
        { await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }

        var id = await FindAsync().ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Unable to resolve category '{key}'.");
        _categoryIds[cacheKey] = id;
        return id;
    }
}
