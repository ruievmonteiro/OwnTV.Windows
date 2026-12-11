using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase Catalog writer facade. Legacy <c>CatalogWriter</c>/<c>CatalogImportSession</c>
/// remain untouched for unmigrated consumers. Full per-source promotion goes through
/// <see cref="MobileCatalogUnitOfWork.PromoteSourceAsync" />; individual source matching and
/// inside-transaction Live writes remain available for composing callers on one connection.
/// </summary>
public sealed class MobileCatalogWriter(MobileDatabase database)
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));
    private readonly MobileCatalogSource _source = new(database ?? throw new ArgumentNullException(nameof(database)));

    public Task<CatalogSourceWriteResult> EnsureSourceWithStatusAsync(
        CatalogSourceDescriptor descriptor,
        CancellationToken ct = default,
        SqliteConnection? connection = null) =>
        _source.EnsureSourceWithStatusAsync(descriptor, ct, connection);

    public async Task<OwnTV.Core.Domain.Source> EnsureSourceAsync(
        CatalogSourceDescriptor descriptor,
        CancellationToken ct = default) =>
        (await EnsureSourceWithStatusAsync(descriptor, ct).ConfigureAwait(false)).Source;

    public Task<long?> FindXtreamSourceIdAsync(string url, string? username, CancellationToken ct = default) =>
        _source.FindXtreamSourceIdAsync(url, username, ct);

    public Task LinkProfileAsync(long profileId, long sourceId, CancellationToken ct = default, SqliteConnection? connection = null) =>
        _source.LinkProfileAsync(profileId, sourceId, ct, connection);

    public Task<MobileCatalogPromotionResult> PromoteSourceAsync(
        CatalogSourceDescriptor source,
        IReadOnlyList<CatalogChannelDraft>? liveChannels = null,
        IReadOnlyList<VodTitle>? vodTitles = null,
        IReadOnlyList<VodEpisode>? vodEpisodes = null,
        CancellationToken ct = default,
        bool replaceVod = false,
        bool pruneVod = true,
        bool replaceLive = false,
        bool preserveProviderConfig = false,
        IReadOnlyList<long>? profileIds = null,
        Func<SqliteConnection, long, CancellationToken, Task>? merge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? sourceMerge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? metadata = null,
        ChannelNameCleanupSettings? channelNameCleanup = null,
        bool pruneEpisodes = true) =>
        MobileCatalogUnitOfWork.PromoteSourceAsync(
            _database,
            source,
            liveChannels,
            vodTitles,
            vodEpisodes,
            ct,
            replaceVod,
            pruneVod,
            replaceLive,
            preserveProviderConfig,
            profileIds,
            merge,
            sourceMerge,
            metadata,
            channelNameCleanup,
            pruneEpisodes);

    /// <summary>
    /// Deletes every channel, category and source (Catalog only; settings/manual EPG feeds are not
    /// touched here), returning how many channels were removed — legacy <c>CatalogWriter.ClearAsync</c> parity.
    /// </summary>
    public async Task<int> ClearAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var removed = Convert.ToInt32(
                await conn.Command("SELECT COUNT(*) FROM channels").ExecuteScalarAsync(token).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture);
            foreach (var sql in new[]
            {
                "DELETE FROM channels;",
                "DELETE FROM categories;",
                "DELETE FROM sources;",
            })
            {
                await using var command = conn.Command(sql);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            return removed;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes Catalog data + EPG owned by one source; profile/user data is not silently rewritten.</summary>
    public async Task DeleteSourceAsync(long sourceId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await using (var epg = conn.Command("DELETE FROM epg_programmes WHERE sourceId = $id").Bind("$id", sourceId))
            { await epg.ExecuteNonQueryAsync(token).ConfigureAwait(false); }

            // Catalog children + windows extensions + FTS cascade/trigger from this source delete.
            await using var source = conn.Command("DELETE FROM sources WHERE id = $id").Bind("$id", sourceId);
            await source.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }
}
