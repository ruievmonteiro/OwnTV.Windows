using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IChannelFavoriteStore" /> on Room <c>favorites</c> (mediaType LIVE,
/// itemId = channel row id) — the same table family <see cref="MobileVodQuery" /> reads for VOD
/// favorites, so every favorite write lands where the corresponding read looks. Channel keys keep
/// the legacy <c>"sourceId:nativeId"</c> format; names come from the current channel row (the
/// legacy store snapshot the name in its sync fact; orphans of deleted channels are therefore not
/// listed — documented difference). Sync-fact replication of favorites remains Wave 6; the
/// synthesized fact key preserves the legacy contract shape for consumers.
/// </summary>
public sealed class MobileChannelFavoriteStore(MobileDatabase database) : IChannelFavoriteStore
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<IReadOnlyList<ChannelFavorite>> ListAsync(long profileId, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT c.sourceId, c.remoteId, c.name FROM favorites f
            JOIN channels c ON c.id = f.itemId
            WHERE f.profileId = $profile AND f.mediaType = 'LIVE'
            ORDER BY f.addedAt DESC;
            """).Bind("$profile", profileId);

        var result = new List<ChannelFavorite>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var channelKey = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture) + ":" + reader.GetString(1);
            result.Add(new ChannelFavorite(
                channelKey,
                reader.GetString(2),
                ChannelFavoriteKeys.Build(profileId, channelKey)));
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
        _ = name; // Room favorites are row-id based; the display name comes from the channel row.

        if (!TryParseChannelKey(channelKey, out var channelId))
        {
            return;
        }

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await using var find = conn.Command("""
                SELECT id FROM channels WHERE sourceId = $source AND remoteId = $native LIMIT 1;
                """).Bind("$source", channelId.SourceId).Bind("$native", channelId.NativeId);
            var value = await find.ExecuteScalarAsync(token).ConfigureAwait(false);
            if (value is null or DBNull)
            {
                return; // unknown/deleted channel: nothing to favorite in Room terms
            }

            var itemId = Convert.ToInt64(value, CultureInfo.InvariantCulture);
            if (favorite)
            {
                await using var insert = conn.Command("""
                    INSERT OR IGNORE INTO favorites (profileId, mediaType, itemId, addedAt)
                    VALUES ($profile, 'LIVE', $item, $now);
                    """).Bind("$profile", profileId).Bind("$item", itemId)
                    .Bind("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            else
            {
                await using var delete = conn.Command("""
                    DELETE FROM favorites WHERE profileId = $profile AND mediaType = 'LIVE' AND itemId = $item;
                    """).Bind("$profile", profileId).Bind("$item", itemId);
                await delete.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Parses the legacy "sourceId:nativeId" channel key (native id may itself contain ':').</summary>
    private static bool TryParseChannelKey(string key, out ChannelId channelId)
    {
        channelId = default;
        var separator = key.IndexOf(':');
        if (separator <= 0 || separator == key.Length - 1 ||
            !long.TryParse(key.AsSpan(0, separator), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sourceId))
        {
            return false;
        }

        channelId = new ChannelId(sourceId, key[(separator + 1)..]);
        return true;
    }
}
