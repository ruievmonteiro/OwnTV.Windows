using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="ITrendingStore" /> on the Room trending model (Wave 3):
/// <see cref="TrendingDao" /> persists snapshot state + items with Mobile generation/attempt
/// semantics; the Windows port fields with no Room column (<c>NextRefreshAtMs</c>, per-item logo
/// URLs) live in <c>windows_trending_extensions</c> (migration v4). Status mapping:
/// Ready ⇄ Eligible, BelowThreshold ⇄ BelowThreshold, NeverBuilt ⇄ NeverBuilt. Saving a Ready
/// snapshot enforces Room validation (eligible ⇒ ≥4 items, ≤10 per media type, consecutive
/// positions) exactly like Mobile; generation ids are minted per save because the port carries
/// none — documented synthesis, not a Mobile-visible behavior change.
/// </summary>
public sealed class MobileTrendingStore(MobileDatabase database) : ITrendingStore
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<OwnTV.Core.Domain.TrendingSnapshot?> GetAsync(long sourceId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var snapshot = await TrendingDao.GetSnapshotAsync(connection, sourceId, ct).ConfigureAwait(false);
        if (snapshot is null)
        {
            return null;
        }

        var (nextRefreshAtMs, logos) = await ReadExtensionAsync(connection, sourceId, ct).ConfigureAwait(false);
        var items = snapshot.Items.Select(item => new TrendingItem(
            item.Position,
            item.MediaType == MediaType.Series ? VodKind.Series : VodKind.Movie,
            item.ProviderStableKey,
            item.TmdbId,
            item.LocalizedTitle,
            item.Year,
            item.PosterPath,
            item.BackdropPath,
            item.Overview,
            item.Rating,
            item.TrailerKey,
            logos.GetValueOrDefault(item.ProviderStableKey),
            item.TrendingRank)).ToList();

        return new OwnTV.Core.Domain.TrendingSnapshot(
            snapshot.State.SourceId,
            FromRoomStatus(snapshot.State.Status),
            snapshot.State.MetadataLanguage,
            snapshot.State.RefreshedAt,
            snapshot.State.CandidateFetchedAt,
            nextRefreshAtMs,
            items);
    }

    public async Task SaveAsync(OwnTV.Core.Domain.TrendingSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var generationId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            var state = new TrendingSnapshotEntity
            {
                SourceId = snapshot.SourceId,
                Status = ToRoomStatus(snapshot.Status),
                MetadataLanguage = snapshot.Language,
                RefreshedAt = snapshot.RefreshedAtMs,
                CandidateFetchedAt = snapshot.CandidateFetchedAtMs,
                GenerationId = generationId,
                ItemCount = snapshot.Items.Count,
                MatchedItemCount = snapshot.Items.Count,
                LastAttemptAt = snapshot.RefreshedAtMs,
                LastAttemptStatus = snapshot.Status == OwnTV.Core.Domain.TrendingSnapshotStatus.BelowThreshold
                    ? TrendingAttemptStatus.BelowThreshold
                    : TrendingAttemptStatus.Success,
            };

            if (snapshot.Status == OwnTV.Core.Domain.TrendingSnapshotStatus.BelowThreshold)
            {
                await TrendingDao.WriteBelowThresholdAsync(conn, state, token).ConfigureAwait(false);
            }
            else
            {
                var items = new List<TrendingItemEntity>(snapshot.Items.Count);
                foreach (var item in snapshot.Items)
                {
                    items.Add(await ToEntityAsync(conn, snapshot.SourceId, generationId, snapshot.RefreshedAtMs, item, token)
                        .ConfigureAwait(false));
                }

                await TrendingDao.ReplaceSnapshotAsync(conn, state, items, token).ConfigureAwait(false);
            }

            await UpsertExtensionAsync(conn, snapshot, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private static async Task<TrendingItemEntity> ToEntityAsync(
        SqliteConnection connection,
        long sourceId,
        string generationId,
        long refreshedAtMs,
        TrendingItem item,
        CancellationToken ct)
    {
        var itemKey = item.ItemKey ?? string.Empty;
        var (providerItemId, providerRemoteId) = await ResolveProviderItemAsync(connection, itemKey, item.Kind, ct)
            .ConfigureAwait(false);
        return new TrendingItemEntity
        {
            SourceId = sourceId,
            Position = item.Position,
            TmdbId = item.TmdbId,
            MediaType = item.Kind == VodKind.Series ? MediaType.Series : MediaType.Movie,
            TrendingRank = item.TrendingRank,
            ProviderItemId = providerItemId,
            ProviderRemoteId = providerRemoteId,
            ProviderStableKey = itemKey,
            ProviderRawName = item.Title,
            CanonicalTitle = item.Title,
            LocalizedTitle = item.Title,
            Year = item.Year,
            Overview = item.Overview,
            PosterPath = item.PosterUrl,
            BackdropPath = item.BackdropUrl,
            Rating = item.Rating,
            TrailerKey = item.TrailerKey,
            GenerationId = generationId,
            RefreshedAt = refreshedAtMs,
        };
    }

    private static async Task<(long ProviderItemId, string? ProviderRemoteId)> ResolveProviderItemAsync(
        SqliteConnection connection,
        string itemKey,
        VodKind kind,
        CancellationToken ct)
    {
        if (!VodKey.TryParse(itemKey, out var key))
        {
            return (0, null);
        }

        var table = kind == VodKind.Series ? "series" : "movies";
        await using var command = connection.Command($"""
            SELECT id FROM {table} WHERE sourceId = $source AND remoteId = $native LIMIT 1;
            """).Bind("$source", key.SourceId).Bind("$native", key.NativeId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var id = value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        return (id, key.NativeId);
    }

    private static async Task<(long NextRefreshAtMs, Dictionary<string, string> Logos)> ReadExtensionAsync(
        SqliteConnection connection,
        long sourceId,
        CancellationToken ct)
    {
        await using var command = connection.Command("""
            SELECT nextRefreshAtMs, logoJson FROM windows_trending_extensions WHERE sourceId = $source;
            """).Bind("$source", sourceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return (0, new Dictionary<string, string>(StringComparer.Ordinal));
        }

        var logos = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!reader.IsDBNull(1))
        {
            try
            {
                logos = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(1))
                        ?? logos;
            }
            catch (JsonException)
            {
                // Corrupt extension payload: logos are decorative; the Room items still read.
            }
        }

        return (reader.GetInt64(0), logos);
    }

    private static async Task UpsertExtensionAsync(
        SqliteConnection connection,
        OwnTV.Core.Domain.TrendingSnapshot snapshot,
        CancellationToken ct)
    {
        var logos = snapshot.Items
            .Where(item => !string.IsNullOrEmpty(item.LogoUrl))
            .GroupBy(item => item.ItemKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().LogoUrl!, StringComparer.Ordinal);
        var logoJson = logos.Count == 0 ? null : JsonSerializer.Serialize(logos);
        await using var command = connection.Command("""
            INSERT INTO windows_trending_extensions (sourceId, nextRefreshAtMs, logoJson)
            VALUES ($source, $next, $logos)
            ON CONFLICT(sourceId) DO UPDATE SET
                nextRefreshAtMs = excluded.nextRefreshAtMs,
                logoJson = excluded.logoJson;
            """).Bind("$source", snapshot.SourceId)
            .Bind("$next", snapshot.NextRefreshAtMs)
            .Bind("$logos", logoJson);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static OwnTV.Core.Domain.TrendingSnapshotStatus FromRoomStatus(OwnTV.Infrastructure.Storage.Mobile.TrendingSnapshotStatus roomStatus) => roomStatus switch
    {
        Mobile.TrendingSnapshotStatus.Eligible => OwnTV.Core.Domain.TrendingSnapshotStatus.Ready,
        Mobile.TrendingSnapshotStatus.BelowThreshold => OwnTV.Core.Domain.TrendingSnapshotStatus.BelowThreshold,
        _ => OwnTV.Core.Domain.TrendingSnapshotStatus.NeverBuilt,
    };

    private static OwnTV.Infrastructure.Storage.Mobile.TrendingSnapshotStatus ToRoomStatus(OwnTV.Core.Domain.TrendingSnapshotStatus status) => status switch
    {
        OwnTV.Core.Domain.TrendingSnapshotStatus.Ready => Mobile.TrendingSnapshotStatus.Eligible,
        OwnTV.Core.Domain.TrendingSnapshotStatus.BelowThreshold => Mobile.TrendingSnapshotStatus.BelowThreshold,
        _ => Mobile.TrendingSnapshotStatus.NeverBuilt,
    };
}
