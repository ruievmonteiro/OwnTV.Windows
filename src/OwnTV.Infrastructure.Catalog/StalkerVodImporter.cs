using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>Imports the Stalker movie and series catalogs into the local VOD library.</summary>
public sealed class StalkerVodImporter(
    StorageDatabase database,
    IStalkerVodSource source,
    ISourceRepository sources) : IVodImporter
{
    private readonly StorageDatabase _database = database;
    private readonly IStalkerVodSource _source = source;
    private readonly ISourceRepository _sources = sources;

    public async Task<VodImportResult> ImportAsync(VodImportRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);

        var batch = await _source.ListAllAsync(ct, request.Progress).ConfigureAwait(false);
        var warnings = batch.Warnings.ToList();
        if (batch.Titles.Count == 0)
        {
            // Empty or unreachable catalogue: keep the existing library intact.
            if (warnings.Count == 0)
            {
                warnings.Add("The portal returned no movie or series titles.");
            }

            return new VodImportResult(0, 0, 0, warnings);
        }

        if (!batch.Titles.Any(title => title.Kind == request.Kind))
        {
            warnings.Add($"The portal returned no {request.Kind.ToString().ToLowerInvariant()} titles.");
        }

        var writer = new CatalogWriter(_database);
        var catalogSource = await writer.EnsureSourceAsync(
            new CatalogSourceDescriptor(
                request.SourceName,
                StalkerSources.Kind,
                _source.PortalUrl,
                _source.PortalUrl),
            ct).ConfigureAwait(false);

        await StalkerSources.MergeLegacyAsync(
            _database,
            await _sources.ListAsync(ct).ConfigureAwait(false),
            catalogSource.Id,
            _source.PortalUrl,
            ct).ConfigureAwait(false);

        var categories = batch.Titles
            .Select(t => t.CategoryName)
            .Distinct(StringComparer.Ordinal)
            .Count();

        if (!request.ReplaceExisting)
        {
            return new VodImportResult(batch.Titles.Count, batch.Episodes.Count, categories, warnings);
        }

        var titles = batch.Titles
            .Select(t => t with { Key = new VodKey(catalogSource.Id, t.Key.NativeId) })
            .ToArray();
        var episodes = batch.Episodes
            .Select(e => e with { SeriesKey = new VodKey(catalogSource.Id, e.SeriesKey.NativeId) })
            .ToArray();

        var result = await new SqliteVodWriter(_database).UpsertSourceAsync(
            catalogSource.Id,
            request.SourceName,
            titles,
            episodes,
            ct,
            prune: request.PruneMissing).ConfigureAwait(false);

        request.Progress?.Report(new PlaylistImportProgress(
            result.Titles,
            result.Titles,
            result.Titles + result.Episodes,
            request.SourceName));
        return result with { Warnings = warnings };
    }
}
