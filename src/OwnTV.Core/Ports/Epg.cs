using OwnTV.Core.Domain;

namespace OwnTV.Core.Ports;

/// <summary>Window and channels requested from an external EPG provider.</summary>
public sealed record EpgRequest(
    IReadOnlyList<string> ChannelKeys,
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc);

/// <summary>Programmes fetched in one EPG refresh.</summary>
public sealed record EpgBatch(
    IReadOnlyList<Programme> Programmes,
    DateTimeOffset FetchedAtUtc);

/// <summary>Reads programmes from an EPG provider. Implemented by OwnTV.Infrastructure.Stalker.</summary>
public interface IEpgSource
{
    Task<EpgBatch> FetchAsync(EpgRequest request, CancellationToken ct = default);
}

/// <summary>Persistence port for EPG data. Owned by Core, implemented by Infrastructure.Storage.</summary>
public interface IEpgStore
{
    Task<int> ApplyAsync(EpgBatch batch, CancellationToken ct = default);
    Task<DateTimeOffset?> LastUpdatedAsync(CancellationToken ct = default);
}

/// <summary>Provider connection settings kept in the local settings table.</summary>
public sealed record EpgSettings(
    string? PortalUrl,
    string? Token,
    string ChannelMap = "");

public interface IEpgSettingsStore
{
    Task<EpgSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(EpgSettings settings, CancellationToken ct = default);
}
