using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Reads cached programmes for a channel/time window.</summary>
public sealed class SqliteProgrammeQuery(StorageDatabase database) : IProgrammeQuery
{
    private readonly StorageDatabase _database = database;

    public async IAsyncEnumerable<Programme> StreamAsync(
        GuideWindow window,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(window);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$from", window.FromUtc.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$to", window.ToUtc.ToUnixTimeMilliseconds());

        var filter = new StringBuilder("WHERE start_ms < $to AND end_ms > $from");
        if (window.ChannelKeys.Count > 0)
        {
            filter.Append(" AND channel_key IN (");
            for (var index = 0; index < window.ChannelKeys.Count; index++)
            {
                if (index > 0)
                {
                    filter.Append(", ");
                }

                var parameter = "$key" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                filter.Append(parameter);
                command.Parameters.AddWithValue(parameter, window.ChannelKeys[index]);
            }

            filter.Append(')');
        }

        command.CommandText = $"""
            SELECT channel_key, start_ms, end_ms, title, description, catchup_url
            FROM epg_programmes
            {filter}
            ORDER BY channel_key, start_ms;
            """;

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            yield return new Programme(
                reader.GetString(0),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5));
        }
    }
}
