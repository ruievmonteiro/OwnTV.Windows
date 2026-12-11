using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IProgrammeQuery" />: guide-window reads over Room
/// <c>epg_programmes</c> (+ catch-up extensions), preserving the legacy consumer contract —
/// overlap window (start &lt; to ∧ stop &gt; from), ordering by (channel key, start), in-memory key
/// filtering, and feed-priority resolution via <see cref="EpgPriority.Resolve" /> when feeds exist.
/// Current/next programme lookups stay available through <see cref="EpgDao" /> snapshot methods.
/// </summary>
public sealed class MobileProgrammeQuery(MobileDatabase database, IEpgFeedStore? feeds = null) : IProgrammeQuery
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));
    private readonly IEpgFeedStore? _feeds = feeds;

    public async Task<IReadOnlyList<Programme>> ListAsync(
        GuideWindow window,
        CancellationToken ct = default)
    {
        var items = new List<Programme>();
        await foreach (var programme in StreamAsync(window, ct).WithCancellation(ct).ConfigureAwait(false))
        {
            items.Add(programme);
        }

        if (_feeds is null || items.Count < 2)
        {
            return items;
        }

        var feeds = await _feeds.ListAsync(ct).ConfigureAwait(false);
        if (feeds.Count == 0)
        {
            return items;
        }

        return EpgPriority.Resolve(items, feeds.Select(feed => feed.Id).ToList());
    }

    public async IAsyncEnumerable<Programme> StreamAsync(
        GuideWindow window,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(window);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT p.epgChannelId, p.startMs, p.stopMs, p.title, p.description, x.catchupUrl, p.sourceId
            FROM epg_programmes p
            LEFT JOIN windows_programme_extensions x ON x.programmeId = p.id
            WHERE p.startMs < $to AND p.stopMs > $from
            ORDER BY p.epgChannelId, p.startMs;
            """).Bind("$from", window.FromUtc.ToUnixTimeMilliseconds())
            .Bind("$to", window.ToUtc.ToUnixTimeMilliseconds());

        // A HashSet avoids a bound on the number of SQL parameters when the guide loads
        // more channels than SQLite's variable limit (legacy parity).
        var keys = window.ChannelKeys.Count > 0
            ? new HashSet<string>(window.ChannelKeys, StringComparer.Ordinal)
            : null;

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var channelKey = reader.GetString(0);
            if (keys is not null && !keys.Contains(channelKey))
            {
                continue;
            }

            yield return new Programme(
                channelKey,
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetInt64(6));
        }
    }
}
