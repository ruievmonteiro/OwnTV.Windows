using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

public sealed class SqliteCategoryQuery(StorageDatabase database) : ICategoryQuery
{
    private readonly StorageDatabase _database = database;

    public async Task<IReadOnlyList<Category>> ListAsync(long? sourceId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var excluded = await CategoryVisibility.ExcludedIdsAsync(connection, ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        if (sourceId is null)
        {
            command.CommandText = "SELECT id, source_id, name FROM categories ORDER BY name;";
        }
        else
        {
            command.CommandText = "SELECT id, source_id, name FROM categories WHERE source_id = $source ORDER BY name;";
            command.Parameters.AddWithValue("$source", sourceId.Value);
        }

        var categories = await ReadAsync(command, ct).ConfigureAwait(false);
        return categories.Where(category => !excluded.Contains(category.Id)).ToList();
    }

    public async Task<IReadOnlyList<Category>> ListAllAsync(long? sourceId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        if (sourceId is null)
        {
            command.CommandText = "SELECT id, source_id, name FROM categories ORDER BY name;";
        }
        else
        {
            command.CommandText = "SELECT id, source_id, name FROM categories WHERE source_id = $source ORDER BY name;";
            command.Parameters.AddWithValue("$source", sourceId.Value);
        }

        return await ReadAsync(command, ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<Category>> ReadAsync(
        SqliteCommand command,
        CancellationToken ct)
    {
        var categories = new List<Category>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            categories.Add(new Category(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2)));
        }

        return categories;
    }
}
