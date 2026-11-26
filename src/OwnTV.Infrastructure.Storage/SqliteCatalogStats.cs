using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

public sealed class SqliteCatalogStats(StorageDatabase database) : ICatalogStats
{
    private readonly StorageDatabase _database = database;

    public async Task<CatalogCounts> GetCountsAsync(CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM sources),
                (SELECT COUNT(*) FROM categories),
                (SELECT COUNT(*) FROM channels WHERE deleted = 0);
            """;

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
        // playlist breakdown.
        _ = profileId;
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT s.id,
                   (SELECT COUNT(*) FROM channels c WHERE c.source_id = s.id AND c.deleted = 0),
                   (SELECT COUNT(*) FROM vod_titles v WHERE v.source_id = s.id AND v.kind = {(int)VodKind.Movie}),
                   (SELECT COUNT(*) FROM vod_titles v WHERE v.source_id = s.id AND v.kind = {(int)VodKind.Series})
              FROM sources s
             ORDER BY s.id;
            """;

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
