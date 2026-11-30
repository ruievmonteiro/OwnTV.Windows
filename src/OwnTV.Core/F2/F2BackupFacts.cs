using System.Text.Json;
using OwnTV.Core.Ports;

namespace OwnTV.Core.F2;

/// <summary>One Xtream account restored from a Windows backup.</summary>
public sealed record F2XtreamSourceSnapshot(
    string Name,
    string Url,
    string Username,
    string Password,
    bool PreferHls = false,
    int CatchupDays = 7,
    bool CatchupPreferHls = false,
    string? UserAgent = null,
    string? Referer = null,
    string? ServerTimeZone = null,
    int GiveUpMs = 0);

/// <summary>
/// The F2 settings carried by a v28 backup. They travel as Windows facts inside the Core-shaped
/// document, so Core blocks stay opaque and <c>payload=21</c> is unchanged.
/// </summary>
public sealed record F2Snapshot(
    IReadOnlyList<F2XtreamSourceSnapshot> XtreamSources,
    IReadOnlyList<EpgFeed> EpgFeeds,
    ProxyConfig Proxy,
    DnsConfig Dns);

public static class F2BackupFacts
{
    public const string XtreamKey = "f2:xtream-sources";
    public const string FeedsKey = "f2:epg-feeds";
    public const string ProxyKey = "f2:proxy";
    public const string DnsKey = "f2:dns";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static IReadOnlyList<Fact> ToFacts(F2Snapshot snapshot, long nowMs, string deviceId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return
        [
            Fact(XtreamKey, JsonSerializer.Serialize(snapshot.XtreamSources, Json), nowMs, deviceId),
            Fact(FeedsKey, EpgFeedJson.Write(snapshot.EpgFeeds), nowMs, deviceId),
            Fact(ProxyKey, JsonSerializer.Serialize(snapshot.Proxy, Json), nowMs, deviceId),
            Fact(DnsKey, JsonSerializer.Serialize(snapshot.Dns, Json), nowMs, deviceId),
        ];
    }

    public static F2Snapshot FromFacts(IEnumerable<Fact> facts)
    {
        var values = facts
            .Where(fact => fact.EntityKey is XtreamKey or FeedsKey or ProxyKey or DnsKey)
            .GroupBy(fact => fact.EntityKey)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(f => f.UpdatedAtUtcMs).First().Json);

        var xtream = values.TryGetValue(XtreamKey, out var sourcesJson)
            ? JsonSerializer.Deserialize<List<F2XtreamSourceSnapshot>>(sourcesJson, Json) ?? []
            : [];
        var feeds = values.TryGetValue(FeedsKey, out var feedsJson)
            ? EpgFeedJson.Parse(feedsJson)
            : [];
        var proxy = values.TryGetValue(ProxyKey, out var proxyJson)
            ? JsonSerializer.Deserialize<ProxyConfig>(proxyJson, Json) ?? new ProxyConfig()
            : new ProxyConfig();
        var dns = values.TryGetValue(DnsKey, out var dnsJson)
            ? JsonSerializer.Deserialize<DnsConfig>(dnsJson, Json) ?? new DnsConfig()
            : new DnsConfig();
        return new F2Snapshot(xtream, feeds, proxy, dns);
    }

    private static Fact Fact(string key, string json, long nowMs, string deviceId) =>
        new(key, json, nowMs, deviceId, false);
}
