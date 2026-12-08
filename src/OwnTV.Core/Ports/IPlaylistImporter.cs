using OwnTV.Core.Domain;

namespace OwnTV.Core.Ports;

/// <summary>
/// One M3U import request. Exactly one of <see cref="Content"/> or <see cref="FilePath"/>
/// must be provided; the other is ignored.
/// </summary>
public sealed record PlaylistImportRequest(
    string SourceName,
    string? SourceUrl = null,
    string Kind = "m3u",
    Stream? Content = null,
    string? FilePath = null,
    bool ReplaceExistingChannels = true,
    ChannelNameCleanupSettings? NameCleanup = null,
    bool PruneMissingVod = true,
    string? UserAgent = null,
    string? Referer = null,
    bool CatchupPreferHls = false);

public sealed record PlaylistImportProgress(
    int LinesRead,
    int EntriesParsed,
    int ChannelsWritten,
    string? CurrentName);

public sealed record PlaylistImportResult(
    long SourceId,
    int Channels,
    int Categories,
    int Skipped,
    TimeSpan Duration,
    IReadOnlyList<string>? EpgUrls = null);

/// <summary>Live channels and VOD written from one M3U playlist.</summary>
public sealed record M3uLibraryImportResult(PlaylistImportResult Channels, VodImportResult Vod);

/// <summary>Result of re-importing one catalog source, including its video library.</summary>
public sealed record SourceResyncResult(PlaylistImportResult Channels, VodImportResult Vod);

/// <summary>Imports an M3U playlist into the catalog. Implemented by OwnTV.Infrastructure.Catalog.</summary>
public interface IPlaylistImporter
{
    Task<PlaylistImportResult> ImportAsync(
        PlaylistImportRequest request,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default);
}
