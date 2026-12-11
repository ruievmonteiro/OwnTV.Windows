using System.Globalization;
using Microsoft.Data.Sqlite;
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
/// Differences from the legacy store, documented: the legacy fetched-at guard on conflict has no
/// Room column and is dropped (per-source/feed batches are authoritative by construction);
/// programme <c>contentHash</c> is stored as 0 (sync-merge metadata the Windows reads never use).
/// Feed programmes use the feed's negative id as sourceId, exactly like the legacy store.
/// </summary>
public sealed class MobileEpgStore(MobileDatabase database) : IEpgStore
{
    private const string LastUpdatedKey = "epg.lastUpdatedMs";
    private const long RetentionMs = 7L * 24 * 60 * 60 * 1000;

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<int> ApplyAsync(long sourceId, EpgBatch batch, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            // Channels directory rows for every channel in the batch (existing rows untouched).
            var channelKeys = batch.Programmes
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
            foreach (var programme in batch.Programmes)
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
                .Bind("$value", batch.FetchedAtUtc.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
            await stamp.ExecuteNonQueryAsync(token).ConfigureAwait(false);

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
