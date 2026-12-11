using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// MobileDatabase M3U Live + VOD + series importer. Parsing/classification/VOD conversion happens
/// before promotion; one <see cref="MobileCatalogUnitOfWork.PromoteSourceAsync" /> transaction then
/// publishes source + profile links + Live + movies + series + seasons + episodes + categories +
/// extensions + FTS + pruning atomically. Nothing here touches legacy StorageDatabase/owntv.db.
/// Fields the existing Windows M3U parser/provider does not supply are preserved when present on
/// already-imported rows; no provider metadata is invented. Application entry points are unchanged.
/// </summary>
public sealed class MobileM3uPlaylistImporter(MobileDatabase database)
{
    public const string Kind = "m3u";
    private const int ProgressInterval = 250;

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<PlaylistImportResult> ImportAsync(
        PlaylistImportRequest request,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default,
        IReadOnlyList<long>? profileIds = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);
        if (request.Content is null && string.IsNullOrWhiteSpace(request.FilePath))
        { throw new ArgumentException("Either Content or FilePath must be provided.", nameof(request)); }

        var stopwatch = Stopwatch.StartNew();
        var stream = request.Content ?? File.OpenRead(request.FilePath!);
        var ownsStream = request.Content is null;
        try
        {
            var source = SourceDescriptor(request);
            var prepared = await PrepareAsync(stream, source, includeVod: false, request, ct).ConfigureAwait(false);
            var result = await _databasePromoteAsync(source, prepared, request, includeVod: false, replaceVod: false, pruneVod: false, ct, profileIds).ConfigureAwait(false);
            _ = result;
            stopwatch.Stop();

            var linesRead = prepared.LinesRead;
            progress?.Report(new PlaylistImportProgress(linesRead, prepared.Channels.Count, prepared.Channels.Count, null));
            return new PlaylistImportResult(
                result.SourceId,
                result.LiveChannelsAttempted,
                result.LiveCategoriesCreated,
                prepared.Skipped,
                stopwatch.Elapsed,
                prepared.EpgUrls);
        }
        finally
        {
            if (ownsStream) { await stream.DisposeAsync().ConfigureAwait(false); }
        }
    }

    /// <summary>Full M3U Live + Movies + Series + Episodes import in ONE atomic source promotion.</summary>
    public async Task<M3uLibraryImportResult> ImportAllAsync(
        PlaylistImportRequest request,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default,
        IReadOnlyList<long>? profileIds = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);
        if (request.Content is null && string.IsNullOrWhiteSpace(request.FilePath))
        { throw new ArgumentException("Either Content or FilePath must be provided.", nameof(request)); }

        var stopwatch = Stopwatch.StartNew();
        var stream = request.Content ?? File.OpenRead(request.FilePath!);
        var ownsStream = request.Content is null;
        try
        {
            var source = SourceDescriptor(request);
            var prepared = await PrepareAsync(stream, source, includeVod: true, request, ct).ConfigureAwait(false);
            var promotion = await _databasePromoteAsync(
                source,
                prepared,
                request,
                includeVod: true,
                replaceVod: false,
                pruneVod: request.PruneMissingVod,
                ct,
                profileIds).ConfigureAwait(false);

            stopwatch.Stop();
            var progressResult = new PlaylistImportProgress(prepared.LinesRead, prepared.Channels.Count, prepared.Channels.Count, null);
            progress?.Report(progressResult);
            var channels = new PlaylistImportResult(
                promotion.SourceId,
                promotion.LiveChannelsAttempted,
                promotion.LiveCategoriesCreated,
                prepared.Skipped,
                stopwatch.Elapsed,
                prepared.EpgUrls);
            var vod = new VodImportResult(
                prepared.Titles.Count,
                prepared.Episodes.Count,
                prepared.Titles.Select(title => title.CategoryName).Distinct(StringComparer.Ordinal).Count());
            return new M3uLibraryImportResult(channels, vod);
        }
        finally
        {
            if (ownsStream) { await stream.DisposeAsync().ConfigureAwait(false); }
        }
    }

    private Task<MobileCatalogPromotionResult> _databasePromoteAsync(
        CatalogSourceDescriptor source,
        PreparedM3u prepared,
        PlaylistImportRequest request,
        bool includeVod,
        bool replaceVod,
        bool pruneVod,
        CancellationToken ct,
        IReadOnlyList<long>? profileIds = null) =>
        MobileCatalogUnitOfWork.PromoteSourceAsync(
            _database,
            source,
            prepared.Channels,
            includeVod ? prepared.Titles : [],
            includeVod ? prepared.Episodes : [],
            ct,
            replaceVod: replaceVod,
            pruneVod: pruneVod,
            replaceLive: request.ReplaceExistingChannels && prepared.Channels.Count > 0,
            preserveProviderConfig: source.PreserveProviderConfig,
            profileIds: profileIds,
            channelNameCleanup: request.NameCleanup);

    private static async Task<PreparedM3u> PrepareAsync(
        Stream stream,
        CatalogSourceDescriptor source,
        bool includeVod,
        PlaylistImportRequest request,
        CancellationToken ct)
    {
        var channels = new List<CatalogChannelDraft>();
        var vodEntries = new List<M3uEntry>();
        var seenLive = new HashSet<string>(StringComparer.Ordinal);
        var linesRead = 0;
        var skipped = 0;
        var order = 0;
        var headerUrlTvg = (string?)null;
        var sourceName = request.SourceName;

        await foreach (var entry in M3uPlaylistParser.ParseAsync(stream, ct, value => headerUrlTvg = value.UrlTvg).ConfigureAwait(false))
        {
            linesRead = entry.LineNumber;
            if (includeVod && M3uVodCollector.IsVodEntry(entry))
            {
                vodEntries.Add(entry);
                order++;
                if (order % ProgressInterval == 0) { /* preparation progress is outside DB transaction */ }
                continue;
            }

            var draft = BuildLiveDraft(entry, order++);
            if (!seenLive.Add(draft.NativeId)) { skipped++; continue; }
            channels.Add(draft);
        }

        var collected = includeVod ? M3uVodCollector.Collect(vodEntries, sourceId: 0, sourceName) : new M3uVodCollection([], []);
        var epgUrls = ParseEpgUrls(headerUrlTvg);
        return new PreparedM3u(channels, [.. collected.Titles], [.. collected.Episodes], linesRead, skipped, epgUrls);
    }

    private static CatalogSourceDescriptor SourceDescriptor(PlaylistImportRequest request) =>
        new(
            request.SourceName,
            request.Kind,
            request.SourceUrl,
            request.FilePath ?? request.SourceUrl,
            UserAgent: request.UserAgent,
            Referer: request.Referer,
            CatchupPreferHls: request.CatchupPreferHls,
            PreserveProviderConfig: true);

    private static CatalogChannelDraft BuildLiveDraft(M3uEntry entry, int order)
    {
        var nativeId = BuildNativeId(entry);
        return new CatalogChannelDraft(
            nativeId,
            entry.Name,
            entry.GroupTitle ?? string.Empty,
            entry.Url,
            entry.LogoUrl,
            entry.IsRadio,
            Catchup: entry.Catchup,
            CatchupDays: entry.CatchupDays,
            CatchupSource: entry.CatchupSource,
            CatchupType: entry.CatchupType,
            CatchupCorrectionMin: entry.CatchupCorrectionMin,
            EpgChannelId: entry.EpgChannelId,
            DirectSource: entry.DirectSource,
            DrmScheme: entry.DrmScheme,
            SortOrder: order); // named `SortOrder`, appended after existing `DrmScheme` fields
    }

    private static IReadOnlyList<string> ParseEpgUrls(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) { return []; }
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string BuildNativeId(M3uEntry entry)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(entry.Url)).AsSpan(0, 8));
        return string.IsNullOrWhiteSpace(entry.TvgId) ? hash : string.Concat(entry.TvgId, "#", hash);
    }

    private sealed record PreparedM3u(
        IReadOnlyList<CatalogChannelDraft> Channels,
        IReadOnlyList<VodTitle> Titles,
        IReadOnlyList<VodEpisode> Episodes,
        int LinesRead,
        int Skipped,
        IReadOnlyList<string> EpgUrls);
}
