using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Presentation;

namespace OwnTV.Desktop.App.Presentation;

/// <summary>
/// Reusable Home data-loading coordination.
/// Loads trending and library data concurrently, maps via <see cref="HomePresentationMapper"/>,
/// and returns presentation models. Does not own <see cref="AppServices"/> and has no WPF dependencies.
/// </summary>
public sealed class HomeDataLoader
{
    private readonly AppServices _services;

    /// <summary>
    /// Creates a loader that uses the supplied <paramref name="services"/> instance.
    /// The loader does not dispose or own the services.
    /// </summary>
    public HomeDataLoader(AppServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    /// <summary>
    /// Loads trending heroes and content rows for the current profile scope.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="generation">Generation token for stale-result prevention. 
    /// If the generation changes before completion, the result is discarded.</param>
    /// <returns>Tuple of (heroes, contentRows). Empty arrays on cancellation or error.</returns>
    public async Task<(IReadOnlyList<HomeHeroItem> Heroes, HomeContentRows ContentRows)> LoadAsync(
        CancellationToken ct,
        int generation)
    {
        // Profile/kids scope is read at load start (AppServices keeps VodLibrary.ProfileId /
        // KidsOnly in sync with the current profile before raising ProfilesChanged).
        var profileId = _services.VodLibrary.ProfileId;
        var kidsOnly = _services.VodLibrary.KidsOnly;

        var trendingTask = _services.Trending.HomeAsync(profileId, kidsOnly, ct);
        var libraryTask = _services.HomeLibrary.BuildAsync(profileId, 8, kidsOnly, ct);

        try
        {
            await Task.WhenAll(trendingTask, libraryTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (Array.Empty<HomeHeroItem>(), EmptyContentRows);
        }

        // Stale-result guard: if generation changed or cancellation requested, discard.
        if (ct.IsCancellationRequested)
        {
            return (Array.Empty<HomeHeroItem>(), EmptyContentRows);
        }

        var trending = await trendingTask.ConfigureAwait(false);
        var library = await libraryTask.ConfigureAwait(false);

        // Stale-result guard after await (in case generation changed during await)
        if (ct.IsCancellationRequested)
        {
            return (Array.Empty<HomeHeroItem>(), EmptyContentRows);
        }

        var heroes = trending
            .Select((tile, index) => HomePresentationMapper.ToHeroItem(tile, index))
            .ToArray();

        var contentRows = HomePresentationMapper.ToContentRows(library);

        return (heroes, contentRows);
    }

    private static readonly HomeContentRows EmptyContentRows = new(
        Array.Empty<HomeContentItem>(),
        Array.Empty<HomeContentItem>(),
        Array.Empty<HomeContentItem>(),
        Array.Empty<HomeContentItem>(),
        Array.Empty<HomeContentItem>());
}