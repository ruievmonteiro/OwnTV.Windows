using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="ICatalogStats" />, mirroring <c>SqliteCatalogStats</c>: counts are
/// what is stored per source (hidden/locked view state does not change the playlist breakdown).
/// Room categories are counted for LIVE only, matching the legacy categories table semantics;
/// deleted channels (Windows extension flag) are excluded.
/// </summary>
public sealed class MobileCatalogStats(MobileDatabase database) : ICatalogStats
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<CatalogCounts> GetCountsAsync(CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT
                (SELECT COUNT(*) FROM sources),
                (SELECT COUNT(*) FROM categories WHERE mediaType = 'LIVE'),
                (SELECT COUNT(*) FROM channels c
                  LEFT JOIN windows_channel_extensions w ON w.channelId = c.id
                  WHERE COALESCE(w.deleted, 0) = 0);
            """);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return new CatalogCounts(0, 0, 0);
        }

        return new CatalogCounts(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetInt32(2));
    }

    public async Task<IReadOnlyList<SourceCounts>> GetSourceCountsAsync(
        CancellationToken ct,
        long profileId = 1)
    {
        // Upstream reports what is stored per source, not what the current UI filters happen to
        // show. Hidden/locked categories are reversible view state and must not change the
        // playlist breakdown (legacy parity; profileId intentionally unused).
        _ = profileId;
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT s.id,
                   (SELECT COUNT(*) FROM channels c
                     LEFT JOIN windows_channel_extensions w ON w.channelId = c.id
                     WHERE c.sourceId = s.id AND COALESCE(w.deleted, 0) = 0),
                   (SELECT COUNT(*) FROM movies m WHERE m.sourceId = s.id),
                   (SELECT COUNT(*) FROM series se WHERE se.sourceId = s.id)
              FROM sources s
             ORDER BY s.id;
            """);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var counts = new List<SourceCounts>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            counts.Add(new SourceCounts(
                reader.GetInt64(0),
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.GetInt32(3)));
        }

        return counts;
    }
}
