using OwnTV.Core.Domain;

namespace OwnTV.Core.Ports;

/// <summary>
/// Window and channels requested from an external EPG provider.
/// <paramref name="ChannelIdMap"/> maps Stalker numeric channel ids to the EPG keys
/// stored in the catalog; it is needed because bulk EPG data is keyed by portal id.
/// A null <paramref name="ToUtc"/> requests no upper horizon, letting the provider decide.
/// </summary>
public sealed record EpgRequest(
    IReadOnlyList<string> ChannelKeys,
    DateTimeOffset FromUtc,
    DateTimeOffset? ToUtc,
    IReadOnlyDictionary<string, string>? ChannelIdMap = null);

/// <summary>Programmes fetched in one EPG refresh.</summary>
public sealed record EpgBatch(
    IReadOnlyList<Programme> Programmes,
    DateTimeOffset FetchedAtUtc);

/// <summary>Progress of a Stalker EPG fetch, reported per completed portal request.</summary>
public sealed record EpgFetchProgress(int Completed, int Total);

/// <summary>Reads programmes from an EPG provider. Implemented by OwnTV.Infrastructure.Stalker.</summary>
public interface IEpgSource
{
    Task<EpgBatch> FetchAsync(EpgRequest request, CancellationToken ct = default);
}

/// <summary>Persistence port for EPG data. Owned by Core, implemented by Infrastructure.Storage.</summary>
public interface IEpgStore
{
    Task<int> ApplyAsync(long sourceId, EpgBatch batch, CancellationToken ct = default);
    Task<DateTimeOffset?> LastUpdatedAsync(CancellationToken ct = default);
}

/// <summary>
/// Provider connection settings kept in the local settings table.
/// <paramref name="RefreshHours"/> is how often Stalker EPG data is refreshed in the background.
/// </summary>
public sealed record EpgSettings(
    string? PortalUrl,
    string? Token,
    string ChannelMap = "",
    string StreamTemplate = "",
    string Mac = "",
    int RefreshHours = 6,
    string? SerialNumber = null,
    string? DeviceId = null,
    string? DeviceId2 = null,
    string? Signature = null,
    string? UserAgent = null,
    string? Referer = null,
    string? Login = null,
    string? Password = null);

public interface IEpgSettingsStore
{
    Task<EpgSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(EpgSettings settings, CancellationToken ct = default);

    /// <summary>MACs remembered per Stalker portal, keyed by normalized portal URL.</summary>
    Task<IReadOnlyDictionary<string, string>> LoadStalkerMacsAsync(CancellationToken ct = default);

    /// <summary>Remembers the MAC accepted by one portal, independently of the active EPG portal.</summary>
    Task SaveStalkerMacAsync(string portalUrl, string mac, CancellationToken ct = default);
}

/// <summary>One live channel advertised by a Stalker portal.</summary>
public sealed record StalkerChannel(
    string Id,
    string EpgKey,
    string Name,
    string? CategoryName,
    string? LogoUrl,
    bool IsRadio,
    string Cmd = "");

/// <summary>Live channel list and stream resolution for a Stalker portal.</summary>
public interface IStalkerPortalSource : IDisposable
{
    string PortalUrl { get; }

    Task<IReadOnlyList<StalkerChannel>> ListChannelsAsync(CancellationToken ct = default);

    /// <summary>Returns a playable URL for one channel using the portal command from the catalog.</summary>
    Task<string> ResolveStreamUrlAsync(string channelId, string cmd, CancellationToken ct = default);
}

/// <summary>Imports Stalker live channels into the local catalog.</summary>
public sealed record StalkerImportRequest(
    string SourceName,
    bool ReplaceExisting = true,
    ChannelNameCleanupSettings? NameCleanup = null);

public interface IStalkerCatalogImporter
{
    Task<PlaylistImportResult> ImportAsync(StalkerImportRequest request, CancellationToken ct = default);
}
