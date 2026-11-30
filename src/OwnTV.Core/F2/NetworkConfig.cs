using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace OwnTV.Core.F2;

/// <summary>One app-wide HTTP proxy; SOCKS and per-source overrides are out of scope in Core 1.0.72.</summary>
public sealed record ProxyConfig(
    bool Enabled = false,
    string Host = "",
    int Port = 0,
    string Username = "",
    string Password = "")
{
    public bool Usable => Enabled && !string.IsNullOrWhiteSpace(Host) && Port is >= 1 and <= 65535;
    public bool HasAuth => !string.IsNullOrWhiteSpace(Username);

    public Uri? ToUri()
    {
        if (!Usable) return null;
        var user = HasAuth ? $"{Uri.EscapeDataString(Username)}:{Uri.EscapeDataString(Password)}@" : string.Empty;
        return new Uri($"http://{user}{Host}:{Port}", UriKind.Absolute);
    }

    /// <summary>Never log the value returned here; it carries proxy credentials.</summary>
    public string? ToMpvProxy() => Usable ? $"http://{(HasAuth ? $"{Uri.EscapeDataString(Username)}:{Uri.EscapeDataString(Password)}@" : "")}{Host}:{Port}" : null;
}

public sealed record DnsConfig(
    bool Enabled = false,
    string Host = "",
    int Port = 53,
    string DohUrl = "")
{
    public bool PlainUsable => Enabled && !string.IsNullOrWhiteSpace(Host) && Port is >= 1 and <= 65535;
    public bool DohUsable => Enabled && !string.IsNullOrWhiteSpace(DohUrl);
}

public static class DohPresets
{
    public const string Google = "https://dns.google/dns-query";
    public const string Cloudflare = "https://cloudflare-dns.com/dns-query";
    public const string Quad9 = "https://dns.quad9.net/dns-query";

    public static IReadOnlyList<(string Name, string Url)> All =>
    [
        ("Google", Google),
        ("Cloudflare", Cloudflare),
        ("Quad9", Quad9)
    ];
}

/// <summary>
/// A DNS lookup with a deadline and a last-good answer. The platform resolver has no deadline of its
/// own, so a hung lookup must not block every reconnect behind it.
/// </summary>
public sealed class BoundedDns
{
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _staleTimeout;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>> _delegate;
    private readonly Dictionary<string, IReadOnlyList<IPAddress>> _lastGood = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<IReadOnlyList<IPAddress>>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public BoundedDns(
        TimeSpan? timeout = null,
        TimeSpan? staleTimeout = null,
        Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>>? resolver = null)
    {
        _timeout = timeout ?? TimeSpan.FromMilliseconds(5000);
        _staleTimeout = staleTimeout ?? TimeSpan.FromMilliseconds(1000);
        _delegate = resolver ?? ResolveSystemAsync;
    }

    public async Task<IReadOnlyList<IPAddress>> LookupAsync(string host, CancellationToken ct = default)
    {
        Task<IReadOnlyList<IPAddress>> pending;
        bool owns;
        lock (_gate)
        {
            var found = _inFlight.TryGetValue(host, out var existing);
            if (!found || existing!.IsCompleted)
            {
                pending = Task.Run(() => _delegate(host, CancellationToken.None), CancellationToken.None);
                _inFlight[host] = pending;
                owns = true;
            }
            else
            {
                pending = existing!;
                owns = false;
            }
        }
        if (owns)
        {
            _ = pending.ContinueWith(t =>
            {
                lock (_gate)
                {
                    if (_inFlight.TryGetValue(host, out var current) && ReferenceEquals(current, pending)) _inFlight.Remove(host);
                    if (t.Status == TaskStatus.RanToCompletion && t.Result.Count > 0) _lastGood[host] = t.Result;
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        var wait = HasLastGood(host) ? _staleTimeout : _timeout;
        try
        {
            var answer = await pending.WaitAsync(wait, ct).ConfigureAwait(false);
            if (answer.Count > 0)
            {
                lock (_gate) _lastGood[host] = answer;
                return answer;
            }
        }
        catch (TimeoutException)
        {
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        lock (_gate)
        {
            if (_lastGood.TryGetValue(host, out var stale)) return stale;
        }
        throw new SocketException((int)SocketError.HostNotFound);
    }

    private bool HasLastGood(string host)
    {
        lock (_gate) return _lastGood.ContainsKey(host);
    }

    private static async Task<IReadOnlyList<IPAddress>> ResolveSystemAsync(string host, CancellationToken ct) =>
        await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
}

/// <summary>Removed from diagnostic output so host names, tokens and credentials are not leaked.</summary>
public static class NetworkRedaction
{
    private static readonly Regex UrlCredentials = new(@"(?<=://)[^/@\s]+@", RegexOptions.Compiled);
    private static readonly Regex QuerySecret = new(@"(?i)([?&](?:password|pass|token|secret|key)=)[^&\s]*", RegexOptions.Compiled);

    public static string Redact(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return QuerySecret.Replace(UrlCredentials.Replace(value, "***@"), "$1***");
    }

    public static string MaskHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "<none>";
        var dot = host.IndexOf('.');
        return dot <= 0 ? $"{host[0]}***" : $"{host[..dot]}***";
    }
}
