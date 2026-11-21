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
}
