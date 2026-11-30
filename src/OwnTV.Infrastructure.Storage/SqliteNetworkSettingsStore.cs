using OwnTV.Core.F2;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>Global proxy and DNS snapshots kept in the general settings document.</summary>
public sealed class SqliteNetworkSettingsStore(IGeneralSettingsStore general) : INetworkSettingsStore
{
    public async Task<ProxyConfig> LoadProxyAsync(CancellationToken ct = default)
    {
        var settings = await general.LoadAsync(ct).ConfigureAwait(false);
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
        var current = await general.LoadAsync(ct).ConfigureAwait(false);
        var next = current
            .With("proxy.enabled", config.Enabled)
            .With("proxy.host", config.Host.Trim())
            .With("proxy.port", Math.Clamp(config.Port, 0, 65535))
            .With("proxy.username", config.Username)
            .With("proxy.password", config.Password);
        await general.SaveAsync(next, ct).ConfigureAwait(false);
    }

    public async Task<DnsConfig> LoadDnsAsync(CancellationToken ct = default)
    {
        var settings = await general.LoadAsync(ct).ConfigureAwait(false);
        return new DnsConfig(
            settings.GetBool("dns.enabled"),
            settings.Get("dns.host"),
            settings.GetInt("dns.port") is var port && port > 0 ? port : 53,
            settings.Get("dns.doh"));
    }

    public async Task SaveDnsAsync(DnsConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var current = await general.LoadAsync(ct).ConfigureAwait(false);
        var next = current
            .With("dns.enabled", config.Enabled)
            .With("dns.host", config.Host.Trim())
            .With("dns.port", Math.Clamp(config.Port, 1, 65535))
            .With("dns.doh", config.DohUrl.Trim());
        await general.SaveAsync(next, ct).ConfigureAwait(false);
    }
}
