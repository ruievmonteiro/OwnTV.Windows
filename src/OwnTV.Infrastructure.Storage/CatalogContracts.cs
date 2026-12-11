namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Shared catalog import contracts (source descriptor + channel draft) used by both the Mobile
/// importers/promotion path and application composition. Extracted from the legacy
/// <c>CatalogWriter</c> file in Wave 7 so the records outlive the legacy writer class.
/// </summary>
public sealed record CatalogSourceDescriptor(
    string Name,
    string Kind,
    string? Url,
    string? ImportOrigin = null,
    string? Username = null,
    string? Password = null,
    string? UserAgent = null,
    string? Referer = null,
    bool PreferHls = false,
    int CatchupDays = 0,
    bool CatchupPreferHls = false,
    string? ServerTimeZone = null,
    int GiveUpMs = 0,
    bool PreserveProviderConfig = false,
    bool SyncLive = true,
    bool SyncMovies = true,
    bool SyncSeries = true);

public sealed record CatalogSourceWriteResult(OwnTV.Core.Domain.Source Source, bool Created);

public sealed record CatalogChannelDraft(
    string NativeId,
    string Name,
    string CategoryName,
    string StreamUrl,
    string? LogoUrl,
    bool IsRadio,
    string? SortKey = null,
    bool Catchup = false,
    int CatchupDays = 0,
    string? CatchupSource = null,
    string? CatchupType = null,
    int CatchupCorrectionMin = 0,
    string? EpgChannelId = null,
    string? DirectSource = null,
    string? DrmScheme = null,
    string? HttpHeaders = null,
    string? DrmConfig = null,
    string? ManifestType = null,
    int? Number = null,
    int? SortOrder = null,
    long? VersionMs = null,
    bool Deleted = false,
    string? CategoryRemoteId = null,
    int? CategorySortOrder = null);
