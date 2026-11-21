using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

public sealed class SqliteSourceRepository(StorageDatabase database) : ISourceRepository
{
    private readonly StorageDatabase _database = database;

    public async Task<IReadOnlyList<Source>> ListAsync(CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, name, kind, url, updated_at_ms, import_origin, category_regex FROM sources ORDER BY name, id;";

        var sources = new List<Source>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            sources.Add(Read(reader));
        }

        return sources;
    }

    public async Task<Source?> GetAsync(long id, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, name, kind, url, updated_at_ms, import_origin, category_regex FROM sources WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task SetCategoryRegexAsync(long sourceId, string regex, CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sources SET category_regex = $regex WHERE id = $id;";
        command.Parameters.AddWithValue("$regex", regex);
        command.Parameters.AddWithValue("$id", sourceId);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static Source Read(Microsoft.Data.Sqlite.SqliteDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetString(6));
}
