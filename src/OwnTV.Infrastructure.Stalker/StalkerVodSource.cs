using System.Collections.Concurrent;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Stalker;

/// <summary>Reads Stalker movie and series catalogs and resolves their single-use links.</summary>
public sealed class StalkerVodSource : IStalkerVodSource
{
    private const int MaxInfoConcurrency = 8;

    private readonly StalkerPortalClient _client;
    private readonly HttpClient? _ownedClient;

    public StalkerVodSource(StalkerEpgOptions options, HttpClient? httpClient = null)
    {
        _ownedClient = httpClient is null ? new HttpClient { Timeout = TimeSpan.FromSeconds(45) } : null;
        _client = new StalkerPortalClient(options, httpClient ?? _ownedClient);
    }

    public string PortalUrl => _client.PortalUrl;

    public async Task<VodCatalogBatch> ListAsync(VodKind kind, CancellationToken ct = default)
    {
        var series = kind == VodKind.Series;
        var categoriesBody = await _client
            .GetStringAsync(StalkerUris.BuildVodCategoriesUri(PortalUrl, series), ct)
            .ConfigureAwait(false);
        var categories = StalkerVodParser.ParseCategories(categoriesBody);

        var titles = new ConcurrentBag<VodTitle>();
        var episodes = new ConcurrentBag<VodEpisode>();

        foreach (var (categoryId, categoryName) in categories)
        {
            var listBody = await _client
                .GetStringAsync(StalkerUris.BuildVodListUri(PortalUrl, series, categoryId), ct)
                .ConfigureAwait(false);
            var parsed = StalkerVodParser.ParseList(listBody, kind, categoryName, 0, PortalUrl, PortalUrl);
            if (parsed.Count == 0)
            {
                continue;
            }

            using var gate = new SemaphoreSlim(MaxInfoConcurrency);
            var tasks = parsed.Select(async title =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var infoBody = await _client
                        .GetStringAsync(StalkerUris.BuildVodInfoUri(PortalUrl, series, title.Key.NativeId[2..]), ct)
                        .ConfigureAwait(false);
                    var (enriched, itemEpisodes) = StalkerVodParser.ParseInfo(infoBody, title, PortalUrl);
                    titles.Add(enriched);
                    foreach (var episode in itemEpisodes)
                    {
                        episodes.Add(episode);
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // A missing info response must not drop the whole category.
                    titles.Add(title);
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        return new VodCatalogBatch(titles.OrderBy(t => t.CategoryName).ThenBy(t => t.Name).ToArray(), episodes.ToArray());
    }

    public async Task<string> ResolveStreamUrlAsync(string cmd, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cmd);

        Exception? lastError = null;
        foreach (var candidate in cmd.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var series in new[] { false, true })
            {
                try
                {
                    var body = await _client.GetStringAsync(
                        StalkerUris.BuildVodStreamUri(PortalUrl, series, candidate), ct).ConfigureAwait(false);
                    var resolved = StalkerVodParser.ResolveStream(body);
                    if (!string.IsNullOrWhiteSpace(resolved))
                    {
                        return resolved;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    lastError = ex;
                }
            }
        }

        throw new InvalidOperationException(
            "O portal não devolveu um stream de vídeo.", lastError);
    }

    public void Dispose()
    {
        _client.Dispose();
        _ownedClient?.Dispose();
    }
}
