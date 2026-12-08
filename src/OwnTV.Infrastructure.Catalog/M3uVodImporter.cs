using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// VOD-only path for the Movies button. It uses the same classifier as the full library
/// import, so a playlist imports identically from either entry point.
/// </summary>
public sealed class M3uVodImporter(StorageDatabase database) : IVodImporter
{
    private readonly StorageDatabase _database = database;

    public async Task<VodImportResult> ImportAsync(VodImportRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Content is null && string.IsNullOrWhiteSpace(request.FilePath))
        {
            throw new ArgumentException("An M3U stream or file path is required.", nameof(request));
        }

        Stream? stream = request.Content;
        var ownsStream = false;
        try
        {
            if (stream is null)
            {
                stream = File.OpenRead(request.FilePath!);
                ownsStream = true;
            }

            var writer = new CatalogWriter(_database);
            var ensured = await writer
                .EnsureSourceWithStatusAsync(
                    new CatalogSourceDescriptor(
                        request.SourceName, M3uPlaylistImporter.Kind, request.FilePath, request.FilePath,
                        PreserveProviderConfig: true),
                    ct)
                .ConfigureAwait(false);
            var catalogSource = ensured.Source;

            try
            {
                var entries = new List<M3uEntry>();
                var line = 0;
                await foreach (var entry in M3uPlaylistParser.ParseAsync(stream, ct).ConfigureAwait(false))
                {
                    line++;
                    if (M3uVodCollector.IsVodEntry(entry))
                    {
                        entries.Add(entry);
                    }

                    request.Progress?.Report(new PlaylistImportProgress(line, line, entries.Count, entry.Name));
                }

                var collection = M3uVodCollector.Collect(entries, catalogSource.Id, request.SourceName);
                var vodWriter = new SqliteVodWriter(_database);
                return request.ReplaceExisting
                    ? await vodWriter.UpsertSourceAsync(
                        catalogSource.Id,
                        request.SourceName,
                        collection.Titles,
                        collection.Episodes,
                        ct,
                        prune: request.PruneMissing).ConfigureAwait(false)
                    : new VodImportResult(collection.Titles.Count, collection.Episodes.Count,
                        collection.Titles.Select(t => t.CategoryName).Distinct(StringComparer.Ordinal).Count());
            }
            catch
            {
                if (ensured.Created)
                {
                    try
                    {
                        await writer.DeleteSourceAsync(catalogSource.Id, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Cleanup is best effort; the original import failure must surface.
                    }
                }

                throw;
            }
        }
        finally
        {
            if (ownsStream && stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
