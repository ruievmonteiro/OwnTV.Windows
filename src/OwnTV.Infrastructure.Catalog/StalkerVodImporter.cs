using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>Imports the Stalker movie and series catalogs into the local VOD library.</summary>
public sealed class StalkerVodImporter(
    StorageDatabase database,
    IStalkerVodSource source,
    ISourceRepository? sources = null) : IVodImporter
{
    private readonly StorageDatabase _database = database;
    private readonly IStalkerVodSource _source = source;
    private readonly ISourceRepository? _sources = sources;

    public async Task<VodImportResult> ImportAsync(VodImportRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);

        var batch = await _source.ListAllAsync(ct).ConfigureAwait(false);
        if (batch.Titles.Count == 0)
        {
            // Empty or unreachable catalogue: keep the existing library intact.
            return new VodImportResult(0, 0, 0);
        }

        var writer = new CatalogWriter(_database);
        var catalogSource = await writer.EnsureSourceAsync(
            new CatalogSourceDescriptor(
                request.SourceName,
                "vod-stalker",
                _source.PortalUrl,
                _source.PortalUrl),
            ct).ConfigureAwait(false);

        await DropLegacySourcesAsync(catalogSource.Id, _source.PortalUrl, ct).ConfigureAwait(false);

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

        var result = await new SqliteVodWriter(_database).UpsertSourceAsync(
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

    private async Task DropLegacySourcesAsync(long currentId, string portalUrl, CancellationToken ct)
    {
        if (_sources is null)
        {
            return;
        }

        var normalized = Normalize(portalUrl);
        var legacy = (await _sources.ListAsync(ct).ConfigureAwait(false))
            .Where(s => s.Id != currentId &&
                        s.Kind.StartsWith("vod-stalker", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(Normalize(s.Url), normalized, StringComparison.OrdinalIgnoreCase))
            .Select(s => s.Id)
            .ToArray();
        var vodWriter = new SqliteVodWriter(_database);
        foreach (var id in legacy)
        {
            await vodWriter.DeleteSourceAsync(id, ct).ConfigureAwait(false);
        }
    }

    private static string Normalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        var value = url.Trim().TrimEnd('/');
        foreach (var suffix in new[] { "/c", "/server", "/stalker_portal" })
        {
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                value = value[..^suffix.Length].TrimEnd('/');
            }
        }

        return value;
    }
}
