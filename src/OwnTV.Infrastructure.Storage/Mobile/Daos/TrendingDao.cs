using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>TrendingDao</c>. Flow-returning Room methods are exposed as snapshot reads here: WPF has
/// no Room <c>Flow</c>, so observing is a consumer concern while the SQL and projection stay identical.
/// </summary>
public static class TrendingDao
{
    /// <summary>Mobile <c>TrendingDao.MIN_ELIGIBLE_ITEMS</c>.</summary>
    public const int MinEligibleItems = 4;

    /// <summary>Mobile <c>TrendingDao.MAX_ITEMS_PER_MEDIA_TYPE</c>.</summary>
    public const int MaxItemsPerMediaType = 10;

    /// <summary>Mobile <c>TrendingDao.MAX_TRENDING_ITEMS</c>.</summary>
    public const int MaxTrendingItems = 10;

    private const string StateColumns =
        "`sourceId`, `status`, `metadataLanguage`, `refreshedAt`, `candidateFetchedAt`, `generationId`, " +
        "`itemCount`, `matchedItemCount`, `lastAttemptAt`, `lastAttemptStatus`, `failureStage`";

    private const string ItemColumns =
        "`sourceId`, `position`, `tmdbId`, `mediaType`, `trendingRank`, `providerItemId`, `providerRemoteId`, " +
        "`providerStableKey`, `providerRawName`, `canonicalTitle`, `providerLanguage`, `advertisedQuality`, " +
        "`advertisedCapabilities`, `localizedTitle`, `originalTitle`, `year`, `overview`, `posterPath`, " +
        "`backdropPath`, `rating`, `trailerKey`, `generationId`, `refreshedAt`";

    public static async Task<TrendingSnapshotEntity?> GetStateAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM trending_snapshots WHERE sourceId = $sourceId LIMIT 1")
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapTrendingSnapshot(reader) : null;
    }

    public static async Task<List<TrendingItemEntity>> GetItemsAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM trending_items WHERE sourceId = $sourceId ORDER BY position")
            .Bind("$sourceId", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<TrendingItemEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapTrendingItem(reader));
        }

        return rows;
    }

    public static async Task<List<TrendingItemEntity>> GetItemsForSourcesAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        await using var command = connection
            .Command($"SELECT * FROM trending_items WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) ORDER BY sourceId, position")
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<TrendingItemEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapTrendingItem(reader));
        }

        return rows;
    }

    public static async Task<List<TrendingItemEntity>> ObserveAllItemsAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM trending_items ORDER BY sourceId, position");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<TrendingItemEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapTrendingItem(reader));
        }

        return rows;
    }

    public static async Task<List<TrendingSnapshotEntity>> ObserveStatesForSourcesAsync(
        SqliteConnection connection,
        IReadOnlyList<long> sourceIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        await using var command = connection
            .Command($"SELECT * FROM trending_snapshots WHERE sourceId IN ({MobileSql.InList("sourceIds", sourceIds.Count)}) ORDER BY sourceId")
            .BindList("sourceIds", sourceIds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<TrendingSnapshotEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapTrendingSnapshot(reader));
        }

        return rows;
    }

    public static async Task<long> UpsertStateAsync(
        SqliteConnection connection,
        TrendingSnapshotEntity state,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO trending_snapshots ({StateColumns}) VALUES ($sourceId, $status, $metadataLanguage, $refreshedAt, $candidateFetchedAt, $generationId, $itemCount, $matchedItemCount, $lastAttemptAt, $lastAttemptStatus, $failureStage)")
            .Bind("$sourceId", state.SourceId)
            .Bind("$status", MobileConverters.ToDb(state.Status))
            .Bind("$metadataLanguage", state.MetadataLanguage)
            .Bind("$refreshedAt", state.RefreshedAt)
            .Bind("$candidateFetchedAt", state.CandidateFetchedAt)
            .Bind("$generationId", state.GenerationId)
            .Bind("$itemCount", state.ItemCount)
            .Bind("$matchedItemCount", state.MatchedItemCount)
            .Bind("$lastAttemptAt", state.LastAttemptAt)
            .Bind("$lastAttemptStatus", MobileConverters.ToDb(state.LastAttemptStatus))
            .Bind("$failureStage", state.FailureStage);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task<List<long>> InsertItemsAsync(
        SqliteConnection connection,
        IReadOnlyList<TrendingItemEntity> items,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        var ids = new List<long>(items.Count);
        foreach (var item in items)
        {
            await using var command = connection
                .Command($"INSERT OR REPLACE INTO trending_items ({ItemColumns}) VALUES ($sourceId, $position, $tmdbId, $mediaType, $trendingRank, $providerItemId, $providerRemoteId, $providerStableKey, $providerRawName, $canonicalTitle, $providerLanguage, $advertisedQuality, $advertisedCapabilities, $localizedTitle, $originalTitle, $year, $overview, $posterPath, $backdropPath, $rating, $trailerKey, $generationId, $refreshedAt)")
                .Bind("$sourceId", item.SourceId)
                .Bind("$position", item.Position)
                .Bind("$tmdbId", item.TmdbId)
                .Bind("$mediaType", MobileConverters.ToDb(item.MediaType))
                .Bind("$trendingRank", item.TrendingRank)
                .Bind("$providerItemId", item.ProviderItemId)
                .Bind("$providerRemoteId", item.ProviderRemoteId)
                .Bind("$providerStableKey", item.ProviderStableKey)
                .Bind("$providerRawName", item.ProviderRawName)
                .Bind("$canonicalTitle", item.CanonicalTitle)
                .Bind("$providerLanguage", item.ProviderLanguage)
                .Bind("$advertisedQuality", item.AdvertisedQuality)
                .Bind("$advertisedCapabilities", item.AdvertisedCapabilities)
                .Bind("$localizedTitle", item.LocalizedTitle)
                .Bind("$originalTitle", item.OriginalTitle)
                .Bind("$year", item.Year)
                .Bind("$overview", item.Overview)
                .Bind("$posterPath", item.PosterPath)
                .Bind("$backdropPath", item.BackdropPath)
                .Bind("$rating", item.Rating)
                .Bind("$trailerKey", item.TrailerKey)
                .Bind("$generationId", item.GenerationId)
                .Bind("$refreshedAt", item.RefreshedAt);
            ids.Add(await command.ExecuteInsertAsync(ct).ConfigureAwait(false));
        }

        return ids;
    }

    public static async Task DeleteItemsAsync(SqliteConnection connection, long sourceId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("DELETE FROM trending_items WHERE sourceId = $sourceId")
            .Bind("$sourceId", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<int> MarkFailureExistingAsync(
        SqliteConnection connection,
        long sourceId,
        long attemptAt,
        string stage,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE trending_snapshots SET lastAttemptAt = $attemptAt, lastAttemptStatus = 'FAILED', failureStage = $stage WHERE sourceId = $sourceId")
            .Bind("$attemptAt", attemptAt)
            .Bind("$stage", stage)
            .Bind("$sourceId", sourceId);
        return await command.ExecuteCountAsync(ct).ConfigureAwait(false);
    }

    public static async Task<long> InsertStateIfMissingAsync(
        SqliteConnection connection,
        TrendingSnapshotEntity state,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        await using var command = connection
            .Command($"INSERT OR IGNORE INTO trending_snapshots ({StateColumns}) VALUES ($sourceId, $status, $metadataLanguage, $refreshedAt, $candidateFetchedAt, $generationId, $itemCount, $matchedItemCount, $lastAttemptAt, $lastAttemptStatus, $failureStage)")
            .Bind("$sourceId", state.SourceId)
            .Bind("$status", MobileConverters.ToDb(state.Status))
            .Bind("$metadataLanguage", state.MetadataLanguage)
            .Bind("$refreshedAt", state.RefreshedAt)
            .Bind("$candidateFetchedAt", state.CandidateFetchedAt)
            .Bind("$generationId", state.GenerationId)
            .Bind("$itemCount", state.ItemCount)
            .Bind("$matchedItemCount", state.MatchedItemCount)
            .Bind("$lastAttemptAt", state.LastAttemptAt)
            .Bind("$lastAttemptStatus", MobileConverters.ToDb(state.LastAttemptStatus))
            .Bind("$failureStage", state.FailureStage);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Mobile <c>recordFailure</c>: update the existing row, or seed it when none exists.</summary>
    public static Task RecordFailureAsync(
        SqliteConnection connection,
        TrendingSnapshotEntity stateIfMissing,
        string stage,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stateIfMissing);
        return MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                var changed = await MarkFailureExistingAsync(conn, stateIfMissing.SourceId, stateIfMissing.LastAttemptAt, stage, token).ConfigureAwait(false);
                if (changed == 0)
                {
                    await InsertStateIfMissingAsync(conn, stateIfMissing, token).ConfigureAwait(false);
                }
            },
            ct);
    }

    /// <summary>Mobile <c>getSnapshot</c>: state plus its items, read under one transaction.</summary>
    public static Task<TrendingSnapshot?> GetSnapshotAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct = default) =>
        MobileTransactions.RunAsync<TrendingSnapshot?>(
            connection,
            async (conn, token) =>
            {
                var state = await GetStateAsync(conn, sourceId, token).ConfigureAwait(false);
                if (state is null)
                {
                    return null;
                }

                return new TrendingSnapshot(state, await GetItemsAsync(conn, sourceId, token).ConfigureAwait(false));
            },
            ct);

    /// <summary>Commit point for a successful eligible refresh; source B is never touched.</summary>
    public static Task ReplaceSnapshotAsync(
        SqliteConnection connection,
        TrendingSnapshotEntity state,
        IReadOnlyList<TrendingItemEntity> items,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(items);
        ValidateReplacement(state, items);
        return MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                await DeleteItemsAsync(conn, state.SourceId, token).ConfigureAwait(false);
                await UpsertStateAsync(conn, state, token).ConfigureAwait(false);
                if (items.Count > 0)
                {
                    await InsertItemsAsync(conn, items, token).ConfigureAwait(false);
                }
            },
            ct);
    }

    /// <summary>A successful response with fewer than five matches replaces the old eligible snapshot.</summary>
    public static Task WriteBelowThresholdAsync(
        SqliteConnection connection,
        TrendingSnapshotEntity state,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Status != TrendingSnapshotStatus.BelowThreshold)
        {
            throw new ArgumentException("Trending state must be BELOW_THRESHOLD.", nameof(state));
        }

        if (state.ItemCount != 0)
        {
            throw new ArgumentException("A below-threshold Trending state carries no items.", nameof(state));
        }

        if (state.LastAttemptStatus != TrendingAttemptStatus.BelowThreshold)
        {
            throw new ArgumentException("A below-threshold Trending state must record a below-threshold attempt.", nameof(state));
        }

        return MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                await DeleteItemsAsync(conn, state.SourceId, token).ConfigureAwait(false);
                await UpsertStateAsync(conn, state, token).ConfigureAwait(false);
            },
            ct);
    }

    private static void ValidateReplacement(TrendingSnapshotEntity state, IReadOnlyList<TrendingItemEntity> items)
    {
        if (state.ItemCount != items.Count)
        {
            throw new ArgumentException("Trending itemCount does not match the items being written.", nameof(items));
        }

        if (state.LastAttemptStatus != TrendingAttemptStatus.Success)
        {
            throw new ArgumentException("Only a successful Trending attempt may replace a snapshot.", nameof(state));
        }

        if (items.Count > MaxTrendingItems)
        {
            throw new ArgumentException($"A Trending snapshot holds at most {MaxTrendingItems} items.", nameof(items));
        }

        var movies = 0;
        var series = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Position != i)
            {
                throw new ArgumentException("Trending items must be stored at consecutive positions from zero.", nameof(items));
            }

            if (item.SourceId != state.SourceId || !string.Equals(item.GenerationId, state.GenerationId, StringComparison.Ordinal))
            {
                throw new ArgumentException("Trending items must belong to the state's source and generation.", nameof(items));
            }

            switch (item.MediaType)
            {
                case MediaType.Movie:
                    movies++;
                    break;
                case MediaType.Series:
                    series++;
                    break;
                default:
                    throw new ArgumentException("Only movies and series may appear in a Trending snapshot.", nameof(items));
            }
        }

        if (movies > MaxItemsPerMediaType || series > MaxItemsPerMediaType)
        {
            throw new ArgumentException($"A Trending snapshot holds at most {MaxItemsPerMediaType} items per media type.", nameof(items));
        }

        if (state.Status == TrendingSnapshotStatus.Eligible)
        {
            if (items.Count < MinEligibleItems)
            {
                throw new ArgumentException($"An eligible Trending snapshot needs at least {MinEligibleItems} items.", nameof(items));
            }
        }
        else if (items.Count != 0)
        {
            throw new ArgumentException("Only an eligible Trending snapshot carries items.", nameof(items));
        }
    }
}
