using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Reads cached programmes for a channel/time window.</summary>
public sealed class SqliteProgrammeQuery(StorageDatabase database, IEpgFeedStore? feeds = null) : IProgrammeQuery
{
    private readonly StorageDatabase _database = database;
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
        await using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$from", window.FromUtc.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$to", window.ToUtc.ToUnixTimeMilliseconds());

        // A HashSet avoids a bound on the number of SQL parameters when the guide loads
        // more channels than SQLite's variable limit.
        var keys = window.ChannelKeys.Count > 0
            ? new HashSet<string>(window.ChannelKeys, StringComparer.Ordinal)
            : null;

        command.CommandText = """
            SELECT channel_key, start_ms, end_ms, title, description, catchup_url, epg_source_id
            FROM epg_programmes
            WHERE start_ms < $to AND end_ms > $from
            ORDER BY channel_key, start_ms;
            """;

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
