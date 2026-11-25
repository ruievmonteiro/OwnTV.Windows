using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>Imports Stalker movies or series into the local VOD catalog.</summary>
public sealed class StalkerVodImporter(StorageDatabase database, IStalkerVodSource source) : IVodImporter
{
    private readonly StorageDatabase _database = database;
    private readonly IStalkerVodSource _source = source;

    public async Task<VodImportResult> ImportAsync(VodImportRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);

        var batch = await _source.ListAsync(request.Kind, ct).ConfigureAwait(false);
        var writer = new CatalogWriter(_database);
        var kind = request.Kind.ToString().ToLowerInvariant();
        var catalogSource = await writer.EnsureSourceAsync(
            new CatalogSourceDescriptor(
                request.SourceName,
                "vod-stalker-" + kind,
                _source.PortalUrl,
                _source.PortalUrl),
            ct).ConfigureAwait(false);

        if (!request.ReplaceExisting)
        {
            return new VodImportResult(batch.Titles.Count, batch.Episodes.Count,
                batch.Titles.Select(t => t.CategoryName).Distinct(StringComparer.Ordinal).Count());
        }

        var titles = batch.Titles
            .Select(t => t with { Key = new VodKey(catalogSource.Id, t.Key.NativeId) })
            .ToArray();
        var episodes = batch.Episodes
            .Select(e => e with { SeriesKey = new VodKey(catalogSource.Id, e.SeriesKey.NativeId) })
            .ToArray();

        var result = await new SqliteVodWriter(_database).ReplaceSourceAsync(
            catalogSource.Id,
            request.SourceName,
            titles,
            episodes,
            ct).ConfigureAwait(false);

        request.Progress?.Report(new PlaylistImportProgress(
            result.Titles,
            result.Titles,
            result.Titles + result.Episodes,
            request.SourceName));
        return result;
    }
}
