using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase device identity (`device.id`/`device.name` in `windows_meta`). Clean-slate per
/// the Wave 6 decision: a fresh GUID is generated on first use and stays stable across restarts;
/// peers paired to a previous identity must re-pair (remote stale entries are not chased by name).
/// The synchronous constructor mirrors the legacy store; production uses <see cref="CreateAsync" />.
/// </summary>
public sealed class MobileDeviceIdentity : IDeviceIdentity
{
    private const string DeviceIdKey = "device.id";
    private const string DeviceNameKey = "device.name";
    private const string DefaultName = "PC OwnTV";

    private readonly MobileDatabase _database;

    public MobileDeviceIdentity(MobileDatabase database, string? defaultName = null)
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
    public static async Task<MobileDeviceIdentity> CreateAsync(
        MobileDatabase database,
        string? defaultName = null,
        CancellationToken ct = default)
    {
        var id = await GetOrCreateAsync(database, DeviceIdKey, () => Guid.NewGuid().ToString("N"), ct).ConfigureAwait(false);
        var name = await GetOrCreateAsync(database, DeviceNameKey, () => defaultName ?? DefaultName, ct).ConfigureAwait(false);
        return new MobileDeviceIdentity(database, id, name);
    }

    private MobileDeviceIdentity(MobileDatabase database, string deviceId, string name)
    {
        _database = database;
        DeviceId = deviceId;
        Name = name;
    }

    private static async Task<string> GetOrCreateAsync(
        MobileDatabase database,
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

    private static async Task<string?> ReadAsync(MobileDatabase database, string key, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT `value` FROM windows_meta WHERE `key` = $key;
            """).Bind("$key", key);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    private static async Task WriteAsync(MobileDatabase database, string key, string value, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
            ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
            """).Bind("$key", key).Bind("$value", value);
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
        using var command = connection.Command("""
            SELECT `value` FROM windows_meta WHERE `key` = $key;
            """).Bind("$key", key);
        return command.ExecuteScalar() as string;
    }

    private void Write(string key, string value)
    {
        using var connection = _database.OpenAsync().GetAwaiter().GetResult();
        using var command = connection.Command("""
            INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
            ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
            """).Bind("$key", key).Bind("$value", value);
        command.ExecuteNonQuery();
    }
}
