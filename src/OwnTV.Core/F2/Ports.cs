using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Core.F2;

/// <summary>One Xtream library import. Credentials are stored with the catalog source, never logged.</summary>
public sealed record XtreamImportRequest(
    string SourceName,
    string ServerUrl,
    string Username,
    string Password,
    bool PreferHls = false,
    int CatchupDays = 7,
    bool CatchupPreferHls = false,
    string? UserAgent = null,
    string? Referer = null,
    string? ServerTimeZone = null,
    int GiveUpMs = 0,
    bool ReplaceExisting = true,
    ChannelNameCleanupSettings? NameCleanup = null,
    SyncScopeChoice Live = SyncScopeChoice.Now,
    SyncScopeChoice Movies = SyncScopeChoice.Now,
    SyncScopeChoice Series = SyncScopeChoice.Now);

public sealed record XtreamLibraryImportResult(
    PlaylistImportResult Channels,
    VodImportResult Vod,
    XtreamAccountDetails Details);

/// <summary>Read-only Xtream panel client. Never logs or persists credentials.</summary>
public interface IXtreamClient
{
    Task<XtreamAccountDetails> AccountStatusAsync(XtreamAccount account, CancellationToken ct = default);
    Task<bool> IsXtreamAccountAsync(XtreamAccount account, CancellationToken ct = default);

    IAsyncEnumerable<XtreamCategory> CategoriesAsync(XtreamAccount account, string kind, CancellationToken ct = default);
    IAsyncEnumerable<XtreamLiveStream> LiveStreamsAsync(XtreamAccount account, string? categoryId = null, CancellationToken ct = default);
    IAsyncEnumerable<XtreamVod> VodStreamsAsync(XtreamAccount account, string? categoryId = null, CancellationToken ct = default);
    IAsyncEnumerable<XtreamSeries> SeriesAsync(XtreamAccount account, string? categoryId = null, CancellationToken ct = default);
    Task<IReadOnlyList<XtreamEpisode>> EpisodesAsync(XtreamAccount account, string seriesId, CancellationToken ct = default);
    Task<IReadOnlyList<XtreamScheduleEntry>> ScheduleAsync(XtreamAccount account, string streamId, CancellationToken ct = default);
    Task<IReadOnlyList<XtreamScheduleEntry>> ShortEpgAsync(XtreamAccount account, string streamId, int limit, CancellationToken ct = default);
    Task<HlsProbeResult> ProbeHlsAsync(XtreamAccount account, string? knownStreamId = null, CancellationToken ct = default);
}

/// <summary>Stores the ordered EPG feeds. The JSON form is the backup contract.</summary>
public interface IEpgFeedStore
{
    Task<IReadOnlyList<EpgFeed>> ListAsync(CancellationToken ct = default);
    Task<EpgFeed?> GetAsync(long id, CancellationToken ct = default);
    Task<EpgFeed> AddAsync(string name, string url, string? userAgent, long? sourceId = null, CancellationToken ct = default);
    Task UpdateAsync(EpgFeed feed, CancellationToken ct = default);
    Task RemoveAsync(long id, CancellationToken ct = default);
    Task LinkAsync(long id, long? sourceId, CancellationToken ct = default);
    Task RemoveProgrammesAsync(long id, CancellationToken ct = default);
    Task RemoveBySourceAsync(long sourceId, CancellationToken ct = default);
    Task RemoveAllLinkedAsync(CancellationToken ct = default);
    Task MarkAsync(long id, long atMs, string? error, CancellationToken ct = default);
    Task MarkErrorAsync(long id, string? error, CancellationToken ct = default);
    Task<bool> MoveAsync(long id, bool up, CancellationToken ct = default);
    Task<string> ExportJsonAsync(CancellationToken ct = default);
    Task<IReadOnlyDictionary<long, long>> MergeJsonAsync(string? raw, CancellationToken ct = default);
}

/// <summary>Parses XMLTV into the shared guide cache under one feed id.</summary>
public interface IXmltvEpgSource
{
    Task<EpgBatch> FetchAsync(long sourceId, string url, string? userAgent, CancellationToken ct = default);
}

/// <summary>Persists the global proxy and DNS snapshots in the general settings document.</summary>
public interface INetworkSettingsStore
{
    Task<ProxyConfig> LoadProxyAsync(CancellationToken ct = default);
    Task SaveProxyAsync(ProxyConfig config, CancellationToken ct = default);
    Task<DnsConfig> LoadDnsAsync(CancellationToken ct = default);
    Task SaveDnsAsync(DnsConfig config, CancellationToken ct = default);
}

/// <summary>Resolves the per-playlist catch-up URL for one guide row.</summary>
public interface ICatchupResolver
{
    string? Resolve(Source source, Channel channel, Programme programme, DateTimeOffset nowUtc);
}
