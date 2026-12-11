using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Complete atomic Catalog promotion for one source. Network/parsing/staging happen outside; this
/// type only promotes already-prepared in-memory data. **All** source + Live + VOD + season/episode
/// + category + profile-link + Windows-extension + FTS + merge changes share one transaction on one
/// SQLite connection. Failure at any hook or write rolls back to the original state; no partial
/// source/Live/VOD state is exposed. `MobileFlow` invalidation is emitted only after outer commit.
/// </summary>
public static class MobileCatalogUnitOfWork
{
    /// <summary>
    /// Process-local per-database + per-source serialization. SQLite remains the cross-process
    /// serialization point; this removes in-process source matching/insertion + read-modify-write
    /// races and guarantees same-source concurrent imports see each other's committed state.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PromotionGates = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<MobileCatalogPromotionResult> PromoteSourceAsync(
        MobileDatabase database,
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
        bool pruneEpisodes = true)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(source);

        var gate = PromotionGates.GetOrAdd(PromotionGateKey(database, source), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await PromoteSourceCoreAsync(
                database,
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
                pruneEpisodes).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static string PromotionGateKey(MobileDatabase database, CatalogSourceDescriptor source)
    {
        var type = CatalogConversions.SourceType(source.Kind, out _);
        var match = source.Url is null ? "name:" + source.Name : "url:" + source.Url;
        var username = source.Username ?? string.Empty;
        return string.Join('\n', database.Path, type, match, username);
    }

    private static async Task<MobileCatalogPromotionResult> PromoteSourceCoreAsync(
        MobileDatabase database,
        CatalogSourceDescriptor source,
        IReadOnlyList<CatalogChannelDraft>? liveChannels,
        IReadOnlyList<VodTitle>? vodTitles,
        IReadOnlyList<VodEpisode>? vodEpisodes,
        CancellationToken ct,
        bool replaceVod,
        bool pruneVod,
        bool replaceLive,
        bool preserveProviderConfig,
        IReadOnlyList<long>? profileIds,
        Func<SqliteConnection, long, CancellationToken, Task>? merge,
        Func<SqliteConnection, long, CancellationToken, Task>? sourceMerge,
        Func<SqliteConnection, long, CancellationToken, Task>? metadata,
        ChannelNameCleanupSettings? channelNameCleanup,
        bool pruneEpisodes)
    {
        var live = liveChannels ?? [];
        var titles = vodTitles ?? [];
        var episodes = vodEpisodes ?? [];
        var sourceDescriptor = preserveProviderConfig ? source with { PreserveProviderConfig = true } : source;

        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        return await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var sourceWriter = new MobileCatalogSource(database); // only DB path needed; connection passed explicitly.
            var sourceResult = await sourceWriter.EnsureSourceWithStatusAsync(sourceDescriptor, token, conn).ConfigureAwait(false);
            var sourceId = sourceResult.Source.Id;

            // Source created/existing; links explicitly chosen. No hidden active-profile assumption.
            if (profileIds is not null)
            {
                foreach (var profileId in profileIds.Distinct())
                {
                    await sourceWriter.LinkProfileAsync(profileId, sourceId, token, conn).ConfigureAwait(false);
                }
            }

            // Live. `replaceLive` removes stale remote rows + empties Live categories for this source
            // while conflict updates preserve ids for retained content.
            var liveSession = new MobileCatalogImportSession(conn, sourceId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), channelNameCleanup);
            foreach (var channel in live)
            {
                await liveSession.AddAsync(channel, token).ConfigureAwait(false);
            }

            if (replaceLive)
            {
                await PruneLiveAsync(conn, sourceId, live.Select(channel => channel.NativeId).ToArray(), token).ConfigureAwait(false);
            }

            // VOD source ids in staged provider data are rebound to the actual source id. Provider
            // remote ids, series remote ids, episode remote ids and per-series scope are unchanged.
            var reboundTitles = titles.Select(title => RebindTitle(title, sourceId)).ToList();
            var reboundEpisodes = episodes.Select(episode => RebindEpisode(episode, sourceId)).ToList();
            var providerName = source.Name;
            var vodWriter = new MobileVodWriter(database); // connection-taking core does not open another DB.
            if (replaceVod)
            {
                await vodWriter.ReplaceSourceOnConnectionAsync(conn, sourceId, providerName, reboundTitles, reboundEpisodes, token).ConfigureAwait(false);
            }
            else
            {
                await vodWriter.UpsertSourceOnConnectionAsync(conn, sourceId, providerName, reboundTitles, reboundEpisodes, token, pruneVod, pruneEpisodes).ConfigureAwait(false);
            }

            // Provider-specific merges (`LegacySourceMerge`, `StalkerSources`, etc.) and metadata
            // promotion are hooks inside THIS transaction; no independently committed nested tx.
            if (sourceMerge is not null) { await sourceMerge(conn, sourceId, token).ConfigureAwait(false); }
            if (merge is not null) { await merge(conn, sourceId, token).ConfigureAwait(false); }
            if (metadata is not null) { await metadata(conn, sourceId, token).ConfigureAwait(false); }

            return new MobileCatalogPromotionResult(
                sourceId,
                sourceResult.Created,
                liveSession.ChannelsWritten,
                liveSession.CategoriesWritten,
                reboundTitles.Count,
                reboundEpisodes.Count,
                sourceResult.Source.Name);
        }, ct).ConfigureAwait(false);
    }

    private static VodTitle RebindTitle(VodTitle title, long sourceId) =>
        title with { Key = title.Key with { SourceId = sourceId } };

    private static VodEpisode RebindEpisode(VodEpisode episode, long sourceId) =>
        episode with { SeriesKey = episode.SeriesKey with { SourceId = sourceId } };

    private static async Task PruneLiveAsync(SqliteConnection connection, long sourceId, IReadOnlyList<string> incomingNativeIds, CancellationToken ct)
    {
        var incoming = incomingNativeIds.ToHashSet(StringComparer.Ordinal);
        var staleIds = new List<long>();
        var existingCount = 0;
        await using (var read = connection.Command("""
            SELECT id, remoteId FROM channels WHERE sourceId = $source AND remoteId IS NOT NULL
            """).Bind("$source", sourceId))
        await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                existingCount++;
                var id = reader.GetInt64(0);
                var remoteId = reader.GetString(1);
                if (!incoming.Contains(remoteId)) { staleIds.Add(id); }
            }
        }

        if (MobileCatalogShrink.ShouldPrune(existingCount, staleIds.Count))
        {
            foreach (var id in staleIds)
            {
                await using var delete = connection.Command("DELETE FROM channels WHERE id = $id").Bind("$id", id);
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        if (MobileCatalogShrink.ShouldPrune(existingCount, staleIds.Count))
        {
            // Remove empty LIVE categories only; Movies/Series + unrelated source/category data survive.
            await using var empty = connection.Command("""
                DELETE FROM categories WHERE sourceId = $source AND mediaType = 'LIVE'
                  AND id NOT IN (SELECT categoryId FROM channels WHERE sourceId = $source AND categoryId IS NOT NULL)
                """).Bind("$source", sourceId);
            await empty.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }
}

/// <summary>Atomic promotion outcome. Counts are staged/input counts; caller verifies persisted details.</summary>
public sealed record MobileCatalogPromotionResult(
    long SourceId,
    bool SourceCreated,
    int LiveChannelsAttempted,
    int LiveCategoriesCreated,
    int VodTitlesSupplied,
    int VodEpisodesSupplied,
    string SourceName);
