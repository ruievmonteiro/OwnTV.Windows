using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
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
    : IPlaylistImporter, IVodImporter
{
    public const string Kind = "m3u";
    private const int ProgressInterval = 250;

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<PlaylistImportResult> ImportAsync(
        PlaylistImportRequest request,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default,
        IReadOnlyList<long>? profileIds = null,
        Func<SqliteConnection, long, CancellationToken, Task>? merge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? sourceMerge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? metadata = null)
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
            var result = await _databasePromoteAsync(source, prepared, request, includeVod: false, replaceVod: false, pruneVod: false, ct, profileIds, merge, sourceMerge, metadata).ConfigureAwait(false);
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
        IReadOnlyList<long>? profileIds = null,
        Func<SqliteConnection, long, CancellationToken, Task>? merge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? sourceMerge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? metadata = null)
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
                profileIds,
                merge,
                sourceMerge,
                metadata).ConfigureAwait(false);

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

    /// <summary>
    /// VOD-only path (legacy <c>M3uVodImporter</c> parity via <see cref="IVodImporter" />): Live
    /// entries in the playlist are ignored — the same classifier runs, but only movies/series/
    /// episodes are promoted. Without <c>ReplaceExisting</c> the source is ensured (and legacy
    /// splits merged) without writing titles, returning the counts the playlist advertised.
    /// </summary>
    public async Task<VodImportResult> ImportVodAsync(
        VodImportRequest request,
        CancellationToken ct = default,
        IReadOnlyList<long>? profileIds = null,
        Func<SqliteConnection, long, CancellationToken, Task>? merge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? sourceMerge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);
        if (request.Content is null && string.IsNullOrWhiteSpace(request.FilePath))
        { throw new ArgumentException("An M3U stream or file path is required.", nameof(request)); }

        var source = new CatalogSourceDescriptor(
            request.SourceName, Kind, request.FilePath, request.FilePath, PreserveProviderConfig: true);
        var synthetic = new PlaylistImportRequest(
            request.SourceName,
            SourceUrl: request.FilePath,
            Kind: Kind,
            Content: request.Content,
            FilePath: request.FilePath,
            ReplaceExistingChannels: false,
            PruneMissingVod: request.PruneMissing);

        var stream = request.Content ?? File.OpenRead(request.FilePath!);
        var ownsStream = request.Content is null;
        try
        {
            var prepared = await PrepareAsync(stream, source, includeVod: true, synthetic, ct).ConfigureAwait(false);
            var categories = prepared.Titles.Select(title => title.CategoryName).Distinct(StringComparer.Ordinal).Count();
            if (!request.ReplaceExisting)
            {
                await _databasePromoteAsync(
                    source,
                    new PreparedM3u([], [], [], 0, 0, []),
                    synthetic,
                    includeVod: false,
                    replaceVod: false,
                    pruneVod: false,
                    ct,
                    profileIds,
                    merge,
                    sourceMerge,
                    metadata,
                    includeLive: false).ConfigureAwait(false);
                return new VodImportResult(prepared.Titles.Count, prepared.Episodes.Count, categories);
            }

            await _databasePromoteAsync(
                source,
                prepared,
                synthetic,
                includeVod: true,
                replaceVod: false,
                pruneVod: request.PruneMissing,
                ct,
                profileIds,
                merge,
                sourceMerge,
                metadata,
                includeLive: false).ConfigureAwait(false);
            var result = new VodImportResult(prepared.Titles.Count, prepared.Episodes.Count, categories);
            request.Progress?.Report(new PlaylistImportProgress(
                result.Titles, result.Titles, result.Titles + result.Episodes, request.SourceName));
            return result;
        }
        finally
        {
            if (ownsStream) { await stream.DisposeAsync().ConfigureAwait(false); }
        }
    }

    Task<PlaylistImportResult> IPlaylistImporter.ImportAsync(
        PlaylistImportRequest request,
        IProgress<PlaylistImportProgress>? progress,
        CancellationToken ct) =>
        ImportAsync(request, progress, ct, profileIds: null);

    Task<VodImportResult> IVodImporter.ImportAsync(VodImportRequest request, CancellationToken ct) =>
        ImportVodAsync(request, ct, profileIds: null);

    private Task<MobileCatalogPromotionResult> _databasePromoteAsync(
        CatalogSourceDescriptor source,
        PreparedM3u prepared,
        PlaylistImportRequest request,
        bool includeVod,
        bool replaceVod,
        bool pruneVod,
        CancellationToken ct,
        IReadOnlyList<long>? profileIds = null,
        Func<SqliteConnection, long, CancellationToken, Task>? merge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? sourceMerge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? metadata = null,
        bool includeLive = true) =>
        MobileCatalogUnitOfWork.PromoteSourceAsync(
            _database,
            source,
            includeLive ? prepared.Channels : [],
            includeVod ? prepared.Titles : [],
            includeVod ? prepared.Episodes : [],
            ct,
            replaceVod: replaceVod,
            pruneVod: pruneVod,
            replaceLive: includeLive && request.ReplaceExistingChannels && prepared.Channels.Count > 0,
            preserveProviderConfig: source.PreserveProviderConfig,
            profileIds: profileIds,
            // Legacy split sources (`vod-m3u`) for this playlist merge into the canonical source
            // inside the same transaction; a matched legacy row is promoted to canonical.
            merge: async (connection, sourceId, token) =>
            {
                var legacyIds = await UnifyLegacySourcesAsync(connection, sourceId, source, token)
                    .ConfigureAwait(false);
                if (legacyIds.Count > 0)
                {
                    await MobileLegacySourceMerge.MergeSourcesOnConnectionAsync(connection, sourceId, legacyIds, token)
                        .ConfigureAwait(false);
                }

                if (merge is not null) { await merge(connection, sourceId, token).ConfigureAwait(false); }
            },
            sourceMerge: sourceMerge,
            metadata: metadata,
            channelNameCleanup: request.NameCleanup);

    /// <summary>Promotes a matched <c>vod-m3u</c> row to canonical and returns other legacy ids for this playlist.</summary>
    private static async Task<IReadOnlyList<long>> UnifyLegacySourcesAsync(
        SqliteConnection connection,
        long canonicalId,
        CatalogSourceDescriptor descriptor,
        CancellationToken ct)
    {
        var descriptorKey = NormalizeKey(descriptor.Url ?? descriptor.ImportOrigin);
        if (descriptorKey.Length == 0)
        {
            descriptorKey = "name:" + descriptor.Name.Trim();
        }

        var legacyIds = new List<long>();
        await using (var read = connection.Command("""
            SELECT s.id, s.name, s.url, w.importOrigin, w.originalKind
            FROM sources s
            LEFT JOIN windows_source_extensions w ON w.sourceId = s.id
            WHERE s.type = 'M3U'
            ORDER BY s.id
            """))
        await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                var name = reader.GetString(1);
                var url = reader.IsDBNull(2) ? null : reader.GetString(2);
                var importOrigin = reader.IsDBNull(3) ? null : reader.GetString(3);
                var originalKind = reader.IsDBNull(4) ? null : reader.GetString(4);
                var isLegacy = originalKind is not null &&
                    originalKind.StartsWith("vod-m3u", StringComparison.OrdinalIgnoreCase);
                if (!isLegacy)
                {
                    continue;
                }

                if (id == canonicalId)
                {
                    // Promoted below, outside the reader.
                    continue;
                }

                var rowOrigin = NormalizeKey(string.IsNullOrWhiteSpace(url) ? importOrigin : url);
                var rowKey = rowOrigin.Length > 0 ? rowOrigin : "name:" + name.Trim();
                if (string.Equals(rowKey, descriptorKey, StringComparison.OrdinalIgnoreCase))
                {
                    legacyIds.Add(id);
                }
            }
        }

        await using (var promote = connection.Command("""
            UPDATE windows_source_extensions SET originalKind = NULL
            WHERE sourceId = $id AND originalKind LIKE 'vod-m3u%'
            """).Bind("$id", canonicalId))
        {
            await promote.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return legacyIds;
    }

    private static string NormalizeKey(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().TrimEnd('/');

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
