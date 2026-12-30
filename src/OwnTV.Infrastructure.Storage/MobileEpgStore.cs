using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IEpgStore" /> on the Room EPG model (Wave 4). One atomic
/// transaction per batch: epg_channels are created for channels seen in the batch, programmes are
/// upserted by the Room natural key (sourceId, epgChannelId, startMs) preserving row ids, catch-up
/// URLs land in <c>windows_programme_extensions</c>, programmes ended more than 7 days ago are
/// pruned, and the last-refresh stamp goes to <c>windows_meta</c>. Parsing/network happen in the
/// callers before <see cref="ApplyAsync" />; a failed batch rolls back with no partial state.
///
/// Concurrency: promotions for the same source/feed are serialized (process-local gate), and a
/// per-source fetched-at stamp in <c>windows_meta</c> (<c>epg.fetched.{sourceId}</c>) makes a
/// stale batch that finishes after a newer one a no-op (returns 0, no prune) — the legacy
/// per-row fetched-at guard expressed at batch granularity without a non-Room column. Programme
/// <c>contentHash</c> is stored as 0 (sync-merge metadata the Windows reads never use; dedupe is
/// by natural key). Feed programmes use the feed's negative id as sourceId, exactly like legacy.
/// </summary>
public sealed class MobileEpgStore(MobileDatabase database) : IEpgStore
{
    private const string LastUpdatedKey = "epg.lastUpdatedMs";
    private const string FetchedKeyPrefix = "epg.fetched.";
    private const long RetentionMs = 7L * 24 * 60 * 60 * 1000;

    private static readonly ConcurrentDictionary<long, SemaphoreSlim> SourceGates = new();

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<int> ApplyAsync(long sourceId, EpgBatch batch, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);

        var gate = SourceGates.GetOrAdd(sourceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ApplyLockedAsync(sourceId, batch, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Fans programmes out to wanted quality-tagged variants of their guide id (Core 1.0.73
    /// GuideIdVariants). Wanted ids are the source's channel EPG ids from the catalog; when the
    /// source has none (standalone feeds), everything is kept under its own key, as before.
    /// </summary>
    private static async Task<List<Programme>> ExpandGuideVariantsAsync(
        SqliteConnection connection, long sourceId, IReadOnlyList<Programme> programmes, CancellationToken ct)
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        await using (var query = connection.Command("""
            SELECT DISTINCT epgChannelId FROM channels
            WHERE sourceId = $source AND epgChannelId IS NOT NULL AND TRIM(epgChannelId) <> '';
            """).Bind("$source", sourceId))
        {
            await using var reader = await query.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetString(0).Trim().ToLowerInvariant();
                if (id.Length > 0)
                {
                    wanted.Add(id);
                }
            }
        }

        IReadOnlyDictionary<string, List<string>> variants = wanted.Count == 0
            ? new Dictionary<string, List<string>>()
            : GuideIdVariants.ByBase(wanted);
        IReadOnlySet<string>? wantedSet = wanted.Count == 0 ? null : wanted;
        var listed = programmes
            .Select(programme => programme.ChannelKey.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);

        var expanded = new List<Programme>(programmes.Count);
        foreach (var programme in programmes)
        {
            var key = programme.ChannelKey.Trim().ToLowerInvariant();
            foreach (var target in GuideIdVariants.Targets(key, wantedSet, variants, listed))
            {
                expanded.Add(target == programme.ChannelKey
                    ? programme
                    : programme with { ChannelKey = target });
            }
        }

        return expanded;
    }

    private async Task<int> ApplyLockedAsync(long sourceId, EpgBatch batch, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var fetchedKey = FetchedKeyPrefix + sourceId.ToString(CultureInfo.InvariantCulture);
            var fetchedMs = batch.FetchedAtUtc.ToUnixTimeMilliseconds();
            long? lastFetched = null;
            await using (var read = conn.Command("""
                SELECT `value` FROM windows_meta WHERE `key` = $key;
                """).Bind("$key", fetchedKey))
            {
                var value = await read.ExecuteScalarAsync(token).ConfigureAwait(false);
                if (value is not null and not DBNull &&
                    long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    lastFetched = parsed;
                }
            }

            if (lastFetched is { } newest && fetchedMs < newest)
            {
                return 0; // stale batch finishing late: newer data already promoted
            }

            // Guide-id variants (Core 1.0.73): a programme listed under a base id is also
            // stored under each wanted quality-tagged variant the guide does not list itself.
            var expanded = await ExpandGuideVariantsAsync(conn, sourceId, batch.Programmes, token)
                .ConfigureAwait(false);

            // Channels directory rows for every channel in the batch (existing rows untouched).
            var channelKeys = expanded
                .Select(programme => programme.ChannelKey)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            foreach (var channelKey in channelKeys)
            {
                await using var channel = conn.Command("""
                    INSERT INTO epg_channels (sourceId, epgChannelId)
                    VALUES ($source, $key)
                    ON CONFLICT(sourceId, epgChannelId) DO NOTHING;
                    """).Bind("$source", sourceId).Bind("$key", channelKey);
                await channel.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            var written = 0;
            foreach (var programme in expanded)
            {
                ct.ThrowIfCancellationRequested();
                var startMs = programme.StartUtc.ToUnixTimeMilliseconds();
                var stopMs = programme.EndUtc.ToUnixTimeMilliseconds();
                long programmeId;
                await using (var upsert = conn.Command("""
                    INSERT INTO epg_programmes (sourceId, epgChannelId, startMs, stopMs, title, description, contentHash, categories, year, rating, lengthMin, episode)
                    VALUES ($source, $key, $start, $stop, $title, $description, 0, NULL, NULL, NULL, NULL, NULL)
                    ON CONFLICT(sourceId, epgChannelId, startMs) DO UPDATE SET
                        stopMs = excluded.stopMs,
                        title = excluded.title,
                        description = excluded.description
                    RETURNING id;
                    """).Bind("$source", sourceId)
                    .Bind("$key", programme.ChannelKey)
                    .Bind("$start", startMs)
                    .Bind("$stop", stopMs)
                    .Bind("$title", programme.Title)
                    .Bind("$description", programme.Description))
                {
                    programmeId = Convert.ToInt64(
                        await upsert.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
                }

                written++;

                if (programme.CatchupUrl is null)
                {
                    await using var deleteExt = conn.Command("""
                        DELETE FROM windows_programme_extensions WHERE programmeId = $id;
                        """).Bind("$id", programmeId);
                    await deleteExt.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
                else
                {
                    await using var ext = conn.Command("""
                        INSERT INTO windows_programme_extensions (programmeId, catchupUrl)
                        VALUES ($id, $url)
                        ON CONFLICT(programmeId) DO UPDATE SET catchupUrl = excluded.catchupUrl;
                        """).Bind("$id", programmeId).Bind("$url", programme.CatchupUrl);
                    await ext.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }

            await EpgDao.PruneAsync(conn,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - RetentionMs, token).ConfigureAwait(false);

            await using var stamp = conn.Command("""
                INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
                ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
                """).Bind("$key", LastUpdatedKey)
                .Bind("$value", fetchedMs.ToString(CultureInfo.InvariantCulture));
            await stamp.ExecuteNonQueryAsync(token).ConfigureAwait(false);

            await using var fetchedStamp = conn.Command("""
                INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
                ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
                """).Bind("$key", fetchedKey)
                .Bind("$value", fetchedMs.ToString(CultureInfo.InvariantCulture));
            await fetchedStamp.ExecuteNonQueryAsync(token).ConfigureAwait(false);

            return written;
        }, ct).ConfigureAwait(false);
    }

    public async Task<DateTimeOffset?> LastUpdatedAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT `value` FROM windows_meta WHERE `key` = $key;
            """).Bind("$key", LastUpdatedKey);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (value is null or DBNull ||
            !long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }
}
