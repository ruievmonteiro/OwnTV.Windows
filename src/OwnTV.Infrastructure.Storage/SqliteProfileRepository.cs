using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

public sealed class SqliteProfileRepository(StorageDatabase database) : IProfileRepository
{
    private readonly StorageDatabase _database = database;

    public async Task<Profile?> CurrentAsync(CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, name, is_kids, pin_hash FROM profiles
            ORDER BY is_current DESC, id
            LIMIT 1;
            """;

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task<Profile> GetAsync(long id, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, is_kids, pin_hash FROM profiles WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            throw new KeyNotFoundException($"Profile {id} does not exist.");
        }

        return Read(reader);
    }

    public async Task<IReadOnlyList<Profile>> ListAsync(CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, is_kids, pin_hash FROM profiles ORDER BY id;";

        var profiles = new List<Profile>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            profiles.Add(Read(reader));
        }

        return profiles;
    }

    public async Task<Profile> CreateAsync(
        string name, bool isKids, string? pinHash, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO profiles (name, is_kids, pin_hash, is_current)
            VALUES ($name, $kids, $pin, 0);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$kids", isKids ? 1 : 0);
        command.Parameters.AddWithValue("$pin", (object?)pinHash ?? DBNull.Value);
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false));
        return await GetAsync(id, ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(
        long id, string name, bool isKids, string? pinHash, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE profiles
            SET name = $name, is_kids = $kids, pin_hash = $pin
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$kids", isKids ? 1 : 0);
        command.Parameters.AddWithValue("$pin", (object?)pinHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            throw new KeyNotFoundException($"Profile {id} does not exist.");
        }
    }

    public async Task SetCurrentAsync(long id, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (Microsoft.Data.Sqlite.SqliteTransaction)
            await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var clear = connection.CreateCommand();
        clear.Transaction = transaction;
        clear.CommandText = "UPDATE profiles SET is_current = 0;";
        await clear.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await using var set = connection.CreateCommand();
        set.Transaction = transaction;
        set.CommandText = "UPDATE profiles SET is_current = 1 WHERE id = $id;";
        set.Parameters.AddWithValue("$id", id);
        if (await set.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            throw new KeyNotFoundException($"Profile {id} does not exist.");
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(long id, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM profiles WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static Profile Read(Microsoft.Data.Sqlite.SqliteDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetInt64(2) != 0,
            reader.IsDBNull(3) ? null : reader.GetString(3));
}
