using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>ProfileDao</c>. Flow-returning Room methods are exposed as snapshot reads here: WPF has
/// no Room <c>Flow</c>, so observing is a consumer concern and the SQL/projection stays identical.
/// </summary>
public static class ProfileDao
{
    private const string Columns = "`id`, `name`, `avatarColor`, `avatarId`, `avatarPath`, `isKids`, `pinHash`, `createdAt`";

    public static Task<List<ProfileEntity>> ObserveAllAsync(SqliteConnection connection, CancellationToken ct = default) =>
        GetAllOnceAsync(connection, ct);

    public static async Task<List<ProfileEntity>> GetAllOnceAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM profiles ORDER BY createdAt ASC");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<ProfileEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapProfile(reader));
        }

        return rows;
    }

    public static async Task DeleteAllAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("DELETE FROM profiles");
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<ProfileEntity?> GetByIdAsync(SqliteConnection connection, long id, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM profiles WHERE id = $id").Bind("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapProfile(reader) : null;
    }

    public static Task<ProfileEntity?> ObserveByIdAsync(SqliteConnection connection, long id, CancellationToken ct = default) =>
        GetByIdAsync(connection, id, ct);

    public static async Task SetAvatarAsync(SqliteConnection connection, long id, int avatarId, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE profiles SET avatarId = $avatarId WHERE id = $id")
            .Bind("$avatarId", avatarId)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task SetAvatarPathAsync(SqliteConnection connection, long id, string? path, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE profiles SET avatarPath = $path WHERE id = $id")
            .Bind("$path", path)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<int> CountAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT COUNT(*) FROM profiles");
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    public static async Task<long> InsertAsync(SqliteConnection connection, ProfileEntity profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO profiles ({Columns}) VALUES ($id, $name, $avatarColor, $avatarId, $avatarPath, $isKids, $pinHash, $createdAt)")
            .Bind("$id", profile.Id == 0 ? null : profile.Id)
            .Bind("$name", profile.Name)
            .Bind("$avatarColor", profile.AvatarColor)
            .Bind("$avatarId", profile.AvatarId)
            .Bind("$avatarPath", profile.AvatarPath)
            .Bind("$isKids", profile.IsKids)
            .Bind("$pinHash", profile.PinHash)
            .Bind("$createdAt", profile.CreatedAt);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task UpdateAsync(SqliteConnection connection, ProfileEntity profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        await using var command = connection
            .Command("""
                UPDATE profiles SET `name` = $name, `avatarColor` = $avatarColor, `avatarId` = $avatarId,
                    `avatarPath` = $avatarPath, `isKids` = $isKids, `pinHash` = $pinHash, `createdAt` = $createdAt
                WHERE id = $id
                """)
            .Bind("$name", profile.Name)
            .Bind("$avatarColor", profile.AvatarColor)
            .Bind("$avatarId", profile.AvatarId)
            .Bind("$avatarPath", profile.AvatarPath)
            .Bind("$isKids", profile.IsKids)
            .Bind("$pinHash", profile.PinHash)
            .Bind("$createdAt", profile.CreatedAt)
            .Bind("$id", profile.Id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task DeleteAsync(SqliteConnection connection, ProfileEntity profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        await using var command = connection.Command("DELETE FROM profiles WHERE id = $id").Bind("$id", profile.Id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task SetPinAsync(SqliteConnection connection, long id, string? pinHash, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE profiles SET pinHash = $pinHash WHERE id = $id")
            .Bind("$pinHash", pinHash)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Mobile <c>ProfileDaoExtensions.resolveExistingProfileId</c>: returns the preferred id when it
    /// still exists, otherwise the first profile row, so stale profile ids never crash a write.
    /// </summary>
    public static async Task<long?> ResolveExistingProfileIdAsync(SqliteConnection connection, long preferredId, CancellationToken ct = default)
    {
        if (preferredId < 0)
        {
            return null;
        }

        var current = await GetByIdAsync(connection, preferredId, ct).ConfigureAwait(false);
        if (current is not null)
        {
            return current.Id;
        }

        var all = await GetAllOnceAsync(connection, ct).ConfigureAwait(false);
        return all.Count > 0 ? all[0].Id : null;
    }
}
