using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Live-TV favourites live in the same replicated facts as the other backup sections. Using the
/// Favorites section directly means no second store can drift from what Local Sync exchanges.
/// </summary>
public sealed class SqliteChannelFavoriteStore(
    StorageDatabase database,
    IDeviceIdentity identity) : IChannelFavoriteStore
{
    private readonly StorageDatabase _database = database;
    private readonly IDeviceIdentity _identity = identity;

    public async Task<IReadOnlyList<ChannelFavorite>> ListAsync(long profileId, CancellationToken ct = default)
    {
        var prefix = string.Concat(
            ChannelFavoriteKeys.Prefix,
            Math.Max(1, profileId).ToString(CultureInfo.InvariantCulture),
            ":");
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT entity_key, json
              FROM sync_facts
             WHERE section = 'Favorites'
               AND entity_key LIKE $prefix
               AND deleted = 0
             ORDER BY updated_at_ms DESC;
            """;
        command.Parameters.AddWithValue("$prefix", prefix + "%");

        var result = new List<ChannelFavorite>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var factKey = reader.GetString(0);
            var name = reader.GetString(1);
            try
            {
                using var document = JsonDocument.Parse(name);
                if (document.RootElement.TryGetProperty("name", out var property))
                {
                    name = property.GetString() ?? name;
                }
            }
            catch (JsonException)
            {
                // Older rows stored the bare name; keep showing them.
            }

            result.Add(new ChannelFavorite(factKey[prefix.Length..], name, factKey));
        }

        return result;
    }

    public async Task SetAsync(
        long profileId,
        string channelKey,
        string name,
        bool favorite,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelKey);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO sync_facts (section, entity_key, json, updated_at_ms, device_id, deleted)
            VALUES ('Favorites', $key, $json, $stamp, $device, $deleted)
            ON CONFLICT (section, entity_key) DO UPDATE SET
                json = excluded.json,
                updated_at_ms = excluded.updated_at_ms,
                device_id = excluded.device_id,
                deleted = excluded.deleted;
            """;
        command.Parameters.AddWithValue(
            "$key",
            ChannelFavoriteKeys.Build(profileId, channelKey));
        command.Parameters.AddWithValue(
            "$json",
            JsonSerializer.Serialize(new Dictionary<string, string> { ["name"] = name ?? string.Empty }));
        command.Parameters.AddWithValue("$stamp", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$device", _identity.DeviceId);
        command.Parameters.AddWithValue("$deleted", favorite ? 0 : 1);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
