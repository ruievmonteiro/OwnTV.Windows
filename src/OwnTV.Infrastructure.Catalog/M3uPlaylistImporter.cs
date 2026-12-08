using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// Parses an M3U playlist and writes it to the catalog in a single transaction.
/// Channels are keyed by <c>tvg-id</c> plus a URL hash, so EPG identity is preserved
/// while HD/SD variants that share an EPG id stay distinct.
/// </summary>
public sealed class M3uPlaylistImporter(StorageDatabase database) : IPlaylistImporter
{
    public const string Kind = "m3u";

    private const int ProgressInterval = 250;

    private readonly StorageDatabase _database = database;

    public async Task<PlaylistImportResult> ImportAsync(
        PlaylistImportRequest request,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);

        if (request.Content is null && string.IsNullOrWhiteSpace(request.FilePath))
        {
            throw new ArgumentException("Either Content or FilePath must be provided.", nameof(request));
        }

        var stopwatch = Stopwatch.StartNew();
        var writer = new CatalogWriter(_database);
        var source = await writer
            .EnsureSourceAsync(
                new CatalogSourceDescriptor(
                    request.SourceName,
                    request.Kind,
                    request.SourceUrl,
                    request.FilePath ?? request.SourceUrl,
                    UserAgent: request.UserAgent,
                    Referer: request.Referer,
                    CatchupPreferHls: request.CatchupPreferHls,
                    PreserveProviderConfig: true),
                ct)
            .ConfigureAwait(false);

        var stream = request.Content ?? File.OpenRead(request.FilePath!);
        var ownsStream = request.Content is null;

        try
        {
            using var session = await writer
                .BeginImportAsync(source.Id, request.ReplaceExistingChannels, ct, request.NameCleanup)
                .ConfigureAwait(false);

            var parsed = 0;
            var skipped = 0;
            var linesRead = 0;

            await foreach (var entry in M3uPlaylistParser.ParseAsync(stream, ct).ConfigureAwait(false))
            {
                linesRead = entry.LineNumber;
                var nativeId = BuildNativeId(entry);

                if (!session.Add(new CatalogChannelDraft(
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
                        DrmScheme: entry.DrmScheme)))
                {
                    skipped++;
                    continue;
                }

                parsed++;
                if (parsed % ProgressInterval == 0)
                {
                    progress?.Report(new PlaylistImportProgress(linesRead, parsed, parsed, entry.Name));
                }
            }

            session.Commit();
            stopwatch.Stop();
            progress?.Report(new PlaylistImportProgress(linesRead, parsed, parsed, null));

            return new PlaylistImportResult(source.Id, session.ChannelsWritten, session.CategoriesWritten, skipped, stopwatch.Elapsed);
        }
        finally
        {
            if (ownsStream)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// One parse, two destinations: VOD entries go to the video library, everything else stays
    /// in Live TV. A live-only playlist never prunes an existing VOD catalogue.
    /// </summary>
    public async Task<M3uLibraryImportResult> ImportAllAsync(
        PlaylistImportRequest request,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);

        if (request.Content is null && string.IsNullOrWhiteSpace(request.FilePath))
        {
            throw new ArgumentException("Either Content or FilePath must be provided.", nameof(request));
        }

        var stopwatch = Stopwatch.StartNew();
        var writer = new CatalogWriter(_database);
        var source = await writer
            .EnsureSourceAsync(
                new CatalogSourceDescriptor(
                    request.SourceName,
                    request.Kind,
                    request.SourceUrl,
                    request.FilePath ?? request.SourceUrl,
                    UserAgent: request.UserAgent,
                    Referer: request.Referer,
                    CatchupPreferHls: request.CatchupPreferHls,
                    PreserveProviderConfig: true),
                ct)
            .ConfigureAwait(false);

        var stream = request.Content ?? File.OpenRead(request.FilePath!);
        var ownsStream = request.Content is null;

        try
        {
            using var session = await writer
                .BeginImportAsync(source.Id, request.ReplaceExistingChannels, ct, request.NameCleanup)
                .ConfigureAwait(false);

            var parsed = 0;
            var skipped = 0;
            var linesRead = 0;
            var vodEntries = new List<M3uEntry>();

            await foreach (var entry in M3uPlaylistParser.ParseAsync(stream, ct).ConfigureAwait(false))
            {
                linesRead = entry.LineNumber;
                if (M3uVodCollector.IsVodEntry(entry))
                {
                    vodEntries.Add(entry);
                    continue;
                }

                var nativeId = BuildNativeId(entry);
                if (!session.Add(new CatalogChannelDraft(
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
                        DrmScheme: entry.DrmScheme)))
                {
                    skipped++;
                    continue;
                }

                parsed++;
                if (parsed % ProgressInterval == 0)
                {
                    progress?.Report(new PlaylistImportProgress(linesRead, parsed, parsed, entry.Name));
                }
            }

            session.Commit();
            stopwatch.Stop();
            progress?.Report(new PlaylistImportProgress(linesRead, parsed, parsed, null));

            var channels = new PlaylistImportResult(
                source.Id,
                session.ChannelsWritten,
                session.CategoriesWritten,
                skipped,
                stopwatch.Elapsed);

            if (vodEntries.Count == 0)
            {
                return new M3uLibraryImportResult(channels, new VodImportResult(0, 0, 0));
            }

            // One playlist is one source: channels, films and series share its id, as upstream does.
            var collection = M3uVodCollector.Collect(vodEntries, source.Id, request.SourceName);
            var vod = await new SqliteVodWriter(_database)
                .UpsertSourceAsync(
                    source.Id,
                    request.SourceName,
                    collection.Titles,
                    collection.Episodes,
                    ct,
                    prune: request.PruneMissingVod)
                .ConfigureAwait(false);

            return new M3uLibraryImportResult(channels, vod);
        }
        finally
        {
            if (ownsStream)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static string BuildNativeId(M3uEntry entry)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(entry.Url)).AsSpan(0, 8));
        return string.IsNullOrWhiteSpace(entry.TvgId) ? hash : string.Concat(entry.TvgId, "#", hash);
    }
}
