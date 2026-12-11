using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Profiles on the Mobile-parity database. Source links (<c>profile_source</c>) move with Catalog,
/// not with this Wave-1 profile flow.
/// </summary>
public sealed class SqliteProfileRepository(MobileDatabase database) : IProfileRepository
{
    private const string ActiveProfileKey = "active_profile_id";

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<Profile?> CurrentAsync(CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await EnsureSeedAsync(connection, ct).ConfigureAwait(false);

        var preferredId = await ReadActiveProfileIdAsync(connection, ct).ConfigureAwait(false) ?? 0;
        var resolvedId = await ProfileDao.ResolveExistingProfileIdAsync(connection, preferredId, ct).ConfigureAwait(false);
        if (resolvedId is null)
        {
            return null;
        }

        if (resolvedId != preferredId)
        {
            await WriteActiveProfileIdAsync(connection, resolvedId.Value, ct).ConfigureAwait(false);
        }

        var entity = await ProfileDao.GetByIdAsync(connection, resolvedId.Value, ct).ConfigureAwait(false);
        return entity is null ? null : Read(entity);
    }

    public async Task<Profile> GetAsync(long id, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var entity = await ProfileDao.GetByIdAsync(connection, id, ct).ConfigureAwait(false);
        return entity is null
            ? throw new KeyNotFoundException($"Profile {id} does not exist.")
            : Read(entity);
    }

    public async Task<IReadOnlyList<Profile>> ListAsync(CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await EnsureSeedAsync(connection, ct).ConfigureAwait(false);

        var profiles = await ProfileDao.GetAllOnceAsync(connection, ct).ConfigureAwait(false); // createdAt ordering (Room observeAll)
        return profiles.Select(Read).ToList();
    }

    public async Task<Profile> CreateAsync(
        string name, bool isKids, string? pinHash, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var id = await ProfileDao.InsertAsync(
            connection,
            new ProfileEntity
            {
                Name = name,
                IsKids = isKids,
                PinHash = pinHash,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            },
            ct).ConfigureAwait(false);

        var created = await ProfileDao.GetByIdAsync(connection, id, ct).ConfigureAwait(false);
        return created is null ? throw new InvalidOperationException("The created profile could not be read back.") : Read(created);
    }

    public async Task UpdateAsync(
        long id, string name, bool isKids, string? pinHash, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection
            .Command("UPDATE profiles SET `name` = $name, `isKids` = $isKids, `pinHash` = $pinHash WHERE id = $id")
            .Bind("$name", name)
            .Bind("$isKids", isKids)
            .Bind("$pinHash", pinHash)
            .Bind("$id", id);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            throw new KeyNotFoundException($"Profile {id} does not exist.");
        }
    }

    public async Task SetCurrentAsync(long id, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var entity = await ProfileDao.GetByIdAsync(connection, id, ct).ConfigureAwait(false);
        if (entity is null)
        {
            throw new KeyNotFoundException($"Profile {id} does not exist.");
        }

        await WriteActiveProfileIdAsync(connection, id, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(long id, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var entity = await ProfileDao.GetByIdAsync(connection, id, ct).ConfigureAwait(false);
        if (entity is null)
        {
            throw new KeyNotFoundException($"Profile {id} does not exist.");
        }

        await ProfileDao.DeleteAsync(connection, entity, ct).ConfigureAwait(false);
    }

    private static async Task EnsureSeedAsync(SqliteConnection connection, CancellationToken ct)
    {
        var count = await ProfileDao.CountAsync(connection, ct).ConfigureAwait(false);
        if (count > 0)
        {
            return;
        }

        var id = await ProfileDao.InsertAsync(
            connection,
            new ProfileEntity
            {
                Name = "Default",
                IsKids = false,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            },
            ct).ConfigureAwait(false);
        await WriteActiveProfileIdAsync(connection, id, ct).ConfigureAwait(false);
    }

    private static async Task<long?> ReadActiveProfileIdAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection
            .Command("SELECT `value` FROM windows_meta WHERE `key` = $key LIMIT 1")
            .Bind("$key", ActiveProfileKey);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (value is null or DBNull)
        {
            return null;
        }

        return long.TryParse(value.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? id
            : null;
    }

    private static async Task WriteActiveProfileIdAsync(SqliteConnection connection, long id, CancellationToken ct)
    {
        await using var command = connection
            .Command("""
                INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
                ON CONFLICT(`key`) DO UPDATE SET `value` = excluded.`value`
                """)
            .Bind("$key", ActiveProfileKey)
            .Bind("$value", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static Profile Read(ProfileEntity entity) =>
        new(entity.Id, entity.Name, entity.IsKids, entity.PinHash);
}
