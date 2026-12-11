using System.Text.Json;
using Microsoft.Data.Sqlite;
using OwnTV.Core.F2;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IGeneralSettingsStore" />: the user-changed general values document
/// (`general.values` JSON) in <c>windows_meta</c>, byte-identical in format to the legacy store
/// (including corrupt-JSON throwing on load — no silent fallback). Writes are serialized through a
/// process-local gate and <see cref="UpdateAsync" /> performs load-modify-save atomically, so
/// concurrent general/network edits cannot lose each other's changes.
/// </summary>
public sealed class MobileGeneralSettingsStore(MobileDatabase database) : IGeneralSettingsStore
{
    private const string ValuesKey = "general.values";

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<GeneralSettings> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        return await LoadCoreAsync(connection, ct).ConfigureAwait(false);
    }

    public async Task SaveAsync(GeneralSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
            await SaveCoreAsync(connection, settings, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Atomic read-modify-write under the write gate; returns the persisted document.</summary>
    public async Task<GeneralSettings> UpdateAsync(
        Func<GeneralSettings, GeneralSettings> transform,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transform);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
            var current = await LoadCoreAsync(connection, ct).ConfigureAwait(false);
            var next = transform(current);
            await SaveCoreAsync(connection, next, ct).ConfigureAwait(false);
            return next;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<GeneralSettings> LoadCoreAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.Command("""
            SELECT `value` FROM windows_meta WHERE `key` = $key;
            """).Bind("$key", ValuesKey);

        var text = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(text))
        {
            return new GeneralSettings();
        }

        var values = JsonSerializer.Deserialize<Dictionary<string, string>>(text);
        return values is null ? new GeneralSettings() : new GeneralSettings(values);
    }

    private static async Task SaveCoreAsync(SqliteConnection connection, GeneralSettings settings, CancellationToken ct)
    {
        await using var command = connection.Command("""
            INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
            ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
            """).Bind("$key", ValuesKey)
            .Bind("$value", JsonSerializer.Serialize(settings.Overrides, new JsonSerializerOptions { WriteIndented = false }));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// MobileDatabase <see cref="INetworkSettingsStore" />: proxy/DNS snapshots inside the general
/// values document, updated through the general store's atomic read-modify-write (no lost updates
/// against concurrent general edits), preserving legacy trim/clamp semantics exactly.
/// </summary>
public sealed class MobileNetworkSettingsStore(MobileGeneralSettingsStore general) : INetworkSettingsStore
{
    private readonly MobileGeneralSettingsStore _general = general ?? throw new ArgumentNullException(nameof(general));

    public async Task<ProxyConfig> LoadProxyAsync(CancellationToken ct = default)
    {
        var settings = await _general.LoadAsync(ct).ConfigureAwait(false);
        return new ProxyConfig(
            settings.GetBool("proxy.enabled"),
            settings.Get("proxy.host"),
            settings.GetInt("proxy.port"),
            settings.Get("proxy.username"),
            settings.Get("proxy.password"));
    }

    public async Task SaveProxyAsync(ProxyConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await _general.UpdateAsync(current => current
            .With("proxy.enabled", config.Enabled)
            .With("proxy.host", config.Host.Trim())
            .With("proxy.port", Math.Clamp(config.Port, 0, 65535))
            .With("proxy.username", config.Username)
            .With("proxy.password", config.Password), ct).ConfigureAwait(false);
    }

    public async Task<DnsConfig> LoadDnsAsync(CancellationToken ct = default)
    {
        var settings = await _general.LoadAsync(ct).ConfigureAwait(false);
        return new DnsConfig(
            settings.GetBool("dns.enabled"),
            settings.Get("dns.host"),
            settings.GetInt("dns.port") is var port && port > 0 ? port : 53,
            settings.Get("dns.doh"));
    }

    public async Task SaveDnsAsync(DnsConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await _general.UpdateAsync(current => current
            .With("dns.enabled", config.Enabled)
            .With("dns.host", config.Host.Trim())
            .With("dns.port", Math.Clamp(config.Port, 1, 65535))
            .With("dns.doh", config.DohUrl.Trim()), ct).ConfigureAwait(false);
    }
}
