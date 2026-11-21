namespace OwnTV.Infrastructure.Storage;

/// <summary>Stable desktop identity persisted in the settings table.</summary>
public interface IDeviceIdentity
{
    string DeviceId { get; }
    string Name { get; }
}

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
