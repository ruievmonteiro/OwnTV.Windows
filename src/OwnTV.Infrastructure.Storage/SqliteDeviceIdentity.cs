using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Stable desktop identity persisted in the settings table.</summary>
public sealed class SqliteDeviceIdentity : IDeviceIdentity
{
    private const string DeviceIdKey = "device.id";
    private const string DeviceNameKey = "device.name";
    private const string DefaultName = "PC OwnTV";

    private readonly StorageDatabase _database;

    public SqliteDeviceIdentity(StorageDatabase database, string? defaultName = null)
    {
        _database = database;
        DeviceId = GetOrCreate(DeviceIdKey, () => Guid.NewGuid().ToString("N"));
        Name = GetOrCreate(DeviceNameKey, () => defaultName ?? DefaultName);
    }

    public string DeviceId { get; }

    public string Name { get; }

    /// <summary>
    /// Async factory: performs the reads/writes without blocking the caller thread.
    /// Use this on the UI thread instead of the synchronous constructor.
    /// </summary>
    public static async Task<SqliteDeviceIdentity> CreateAsync(
        StorageDatabase database,
        string? defaultName = null,
        CancellationToken ct = default)
    {
        var id = await GetOrCreateAsync(database, DeviceIdKey, () => Guid.NewGuid().ToString("N"), ct).ConfigureAwait(false);
        var name = await GetOrCreateAsync(database, DeviceNameKey, () => defaultName ?? DefaultName, ct).ConfigureAwait(false);
        return new SqliteDeviceIdentity(database, id, name);
    }

    private SqliteDeviceIdentity(StorageDatabase database, string deviceId, string name)
    {
        _database = database;
        DeviceId = deviceId;
        Name = name;
    }

    private static async Task<string> GetOrCreateAsync(
        StorageDatabase database,
        string key,
        Func<string> factory,
        CancellationToken ct)
    {
        var existing = await ReadAsync(database, key, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(existing))
        {
            return existing;
        }

        var value = factory();
        await WriteAsync(database, key, value, ct).ConfigureAwait(false);
        return value;
    }

    private static async Task<string?> ReadAsync(StorageDatabase database, string key, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    private static async Task WriteAsync(StorageDatabase database, string key, string value, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private string GetOrCreate(string key, Func<string> factory)
    {
        var existing = Read(key);
        if (!string.IsNullOrEmpty(existing))
        {
            return existing;
        }

        var value = factory();
        Write(key, value);
        return value;
    }

    private string? Read(string key)
    {
        using var connection = _database.OpenAsync().GetAwaiter().GetResult();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    private void Write(string key, string value)
    {
        using var connection = _database.OpenAsync().GetAwaiter().GetResult();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT (key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }
}
