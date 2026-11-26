using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class SourceResyncTests
{
    [Fact]
    public async Task StalkerImporter_ReportsEmptyCatalogueInsteadOfSilentSuccess()
    {
        using var temp = await TempDatabase.CreateAsync();
        var importer = new StalkerVodImporter(
            temp.Database,
            new EmptyVodSource(),
            new SqliteSourceRepository(temp.Database));

        var result = await importer.ImportAsync(
            new VodImportRequest("Stalker", VodKind.Movie),
            TestContext.Current.CancellationToken);

        Assert.Equal(0, result.Titles);
        Assert.Contains(result.Warnings, warning => warning.Contains("no movie or series titles", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class EmptyVodSource : IStalkerVodSource
    {
        public string PortalUrl => "http://portal.example";

        public Task<VodCatalogBatch> ListAsync(VodKind kind, CancellationToken ct = default) =>
            Task.FromResult(new VodCatalogBatch([], []));

        public Task<VodCatalogBatch> ListAllAsync(
            CancellationToken ct = default,
            IProgress<PlaylistImportProgress>? progress = null) =>
            Task.FromResult(new VodCatalogBatch([], []));

        public Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(
            string nativeId,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<VodEpisode>>([]);

        public Task<string> ResolveStreamUrlAsync(string cmd, CancellationToken ct = default) =>
            Task.FromResult(string.Empty);

        public void Dispose()
        {
        }
    }
}
