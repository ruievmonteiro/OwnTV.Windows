using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Vod;

public sealed record VodLibrarySnapshot(
    IReadOnlyList<VodTitle> Titles,
    IReadOnlyList<VodCategoryInfo> Categories,
    IReadOnlySet<string> Favorites,
    IReadOnlyDictionary<string, VodProgress> Progress,
    int Total,
    bool HasPin,
    IReadOnlySet<string> UnlockedCategories,
    IReadOnlySet<string> LockedCategories);

/// <summary>
/// Application-level library state: merges catalog rows with per-profile state,
/// applies the category PIN gate and caches TMDB metadata onto the displayed titles.
/// </summary>
public sealed class VodLibraryService(
    IVodQuery query,
    IVodLibraryStore store,
    ITmdbVodClient? tmdb = null,
    IStalkerVodSource? stalker = null,
    IVodWriter? writer = null,
    PinGate? pinGate = null)
{
    private readonly IVodQuery _query = query;
    private readonly IVodLibraryStore _store = store;
    private readonly ITmdbVodClient? _tmdb = tmdb;
    private readonly PinGate _pinGate = pinGate ?? new PinGate();
    private IStalkerVodSource? _stalker = stalker;
    private readonly IVodWriter? _writer = writer;
    private readonly HashSet<string> _unlocked = new(StringComparer.Ordinal);
    private long _profileId = 1;
    private bool _loaded;

    /// <summary>Where enrichment comes from: off/provider use catalog data, tmdb uses the cached API result.</summary>
    public string MetadataSource { get; set; } = "provider";

    private bool UseMetadata => string.Equals(MetadataSource, "tmdb", StringComparison.OrdinalIgnoreCase);

    public long ProfileId
    {
        get => _profileId;
        set
        {
            _profileId = Math.Max(1, value);
            _unlocked.Clear();
            _loaded = false;
        }
    }

    /// <summary>Kids profile: adult categories are filtered at the query, not only in the view.</summary>
    public bool KidsOnly
    {
        get => _kidsOnly;
        set
        {
            if (_kidsOnly == value)
            {
                return;
            }

            _kidsOnly = value;
            Relock();
        }
    }

    private bool _kidsOnly;

    public bool HasPin => !string.IsNullOrEmpty(_pin);
    private string? _pin;

    public async Task EnsureLoadedAsync(CancellationToken ct = default)
    {
        if (_loaded)
        {
            return;
        }

        _pin = await _store.GetSettingAsync("pin", ct).ConfigureAwait(false);
        _loaded = true;
    }

    /// <summary>Page size used by the library grid when it loads the first batch.</summary>
    public const int DefaultPageSize = 120;

    /// <summary>
    /// SQLite providers complete synchronously, so the whole snapshot is built on a worker thread.
    /// Callers resume on their own context with an already-materialized result.
    /// </summary>
    public Task<VodLibrarySnapshot> LoadAsync(
        VodKind kind,
        string category,
        string search,
        VodSort sort,
        CancellationToken ct = default) =>
        LoadPageAsync(kind, category, search, sort, 0, DefaultPageSize, ct);

    /// <summary>
    /// Loads one page of titles. Later pages keep the per-profile state but skip category loading.
    /// The total is always the full filtered count so callers can tell when to stop paging.
    /// </summary>
    public async Task<VodLibrarySnapshot> LoadPageAsync(
        VodKind kind,
        string category,
        string search,
        VodSort sort,
        int offset,
        int limit,
        CancellationToken ct = default)
    {
        var start = Math.Max(0, offset);
        var size = Math.Clamp(limit, 1, 1000);
        return await Task.Run(
            () => LoadCoreAsync(kind, category, search, sort, start, size, ct),
            ct).ConfigureAwait(false);
    }

    private async Task<VodLibrarySnapshot> LoadCoreAsync(
        VodKind kind,
        string category,
        string search,
        VodSort sort,
        int offset,
        int limit,
        CancellationToken ct)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);

        var filter = new VodFilter(
            kind,
            category,
            search,
            sort,
            _profileId,
            offset,
            limit,
            _unlocked,
            _kidsOnly);
        var titles = await _query.ListAsync(filter, ct).ConfigureAwait(false);
        var categories = offset == 0
            ? await _query.ListCategoriesAsync(kind, _kidsOnly, ct).ConfigureAwait(false)
            : Array.Empty<VodCategoryInfo>();
        var favorites = await _store.ListFavoritesAsync(_profileId, kind, ct).ConfigureAwait(false);
        var progress = await _store.ListProgressAsync(_profileId, ct).ConfigureAwait(false);
        var hidden = await _store.ListHiddenAsync(_profileId, ct).ConfigureAwait(false);
        var locked = await _store.ListLockedCategoriesAsync(ct).ConfigureAwait(false);

        var visible = titles.Where(title => !hidden.Contains(title.Key.Value)).ToArray();
        var metadata = UseMetadata && visible.Length > 0
            ? await _store.ListMetadataAsync(visible.Select(title => title.Key.Value).ToArray(), ct).ConfigureAwait(false)
            : EmptyMetadata;
        var merged = new List<VodTitle>(visible.Length);
        foreach (var title in visible)
        {
            metadata.TryGetValue(title.Key.Value, out var item);
            merged.Add(ApplyMetadata(title, item));
        }

        var total = await _query.CountAsync(
            kind,
            category,
            search,
            _kidsOnly,
            ct).ConfigureAwait(false);

        return new VodLibrarySnapshot(
            merged,
            categories,
            favorites,
            progress,
            total,
            HasPin,
            _unlocked,
            locked);
    }

    private static readonly IReadOnlyDictionary<string, VodMetadata> EmptyMetadata =
        new Dictionary<string, VodMetadata>(StringComparer.Ordinal);

    public async Task<VodTitle?> GetAsync(VodKey key, CancellationToken ct = default)
    {
        var title = await _query.GetAsync(key, ct).ConfigureAwait(false);
        if (title is null || !AdultCategoryClassifier.Allows(_kidsOnly, title.CategoryName))
        {
            return null;
        }

        var metadata = UseMetadata
            ? await _store.GetMetadataAsync(key.Value, ct).ConfigureAwait(false)
            : null;
        return ApplyMetadata(title, metadata);
    }

    public async Task<IReadOnlyList<VodTitle>> MoreInCategoryAsync(
        VodTitle title,
        VodKey exclude,
        CancellationToken ct = default)
    {
        var filter = new VodFilter(title.Kind, title.CategoryName, string.Empty, VodSort.Name, _profileId, 0, 60, _unlocked, _kidsOnly);
        var titles = await _query.ListAsync(filter, ct).ConfigureAwait(false);
        var result = new List<VodTitle>();
        foreach (var item in titles)
        {
            if (item.Key == exclude || result.Count >= 8)
            {
                continue;
            }

            var metadata = UseMetadata
                ? await _store.GetMetadataAsync(item.Key.Value, ct).ConfigureAwait(false)
                : null;
            result.Add(ApplyMetadata(item, metadata));
        }

        return result;
    }

    public void SetStalkerSource(IStalkerVodSource? source) => _stalker = source;

    public async Task<IReadOnlyList<VodEpisode>> ListEpisodesAsync(
        VodKey seriesKey,
        CancellationToken ct = default)
    {
        var cached = await _query.ListEpisodesAsync(seriesKey, ct).ConfigureAwait(false);
        if (cached.Count > 0 ||
            _stalker is null ||
            _writer is null ||
            !seriesKey.NativeId.StartsWith("s:", StringComparison.Ordinal))
        {
            return EpisodeOrder.Sort(cached);
        }

        var fetched = await _stalker
            .ListEpisodesAsync(seriesKey.NativeId[2..], ct)
            .ConfigureAwait(false);
        if (fetched.Count == 0)
        {
            return cached;
        }

        var episodes = EpisodeOrder.Sort(fetched.Select(e => e with { SeriesKey = seriesKey }));
        await _writer.UpsertEpisodesAsync(seriesKey.SourceId, episodes, ct).ConfigureAwait(false);
        return episodes;
    }

    public async Task<bool> IsFavoriteAsync(VodKey key, CancellationToken ct = default)
    {
        var favorites = await _store.ListFavoritesAsync(_profileId, key.Kind(), ct).ConfigureAwait(false);
        return favorites.Contains(key.Value);
    }

    public Task SetFavoriteAsync(VodTitle title, bool favorite, CancellationToken ct = default) =>
        _store.SetFavoriteAsync(_profileId, title.Kind, title.Key.Value, favorite, ct);

    public Task SetHiddenAsync(VodTitle title, bool hidden, CancellationToken ct = default) =>
        _store.SetHiddenAsync(_profileId, title.Key.Value, hidden, ct);

    public Task RecordHistoryAsync(VodTitle title, CancellationToken ct = default) =>
        _store.RecordHistoryAsync(_profileId, title.Kind, title.Key.Value, ct);

    public async Task<long> GetResumeSecondsAsync(string itemKey, CancellationToken ct = default)
    {
        var progress = await _store.GetProgressAsync(_profileId, itemKey, ct).ConfigureAwait(false);
        return progress is null || progress.DurationMs <= 0 || progress.PositionMs < 10_000
            ? 0
            : progress.PositionMs / 1000;
    }

    public Task SaveProgressAsync(string itemKey, long positionMs, long durationMs, CancellationToken ct = default)
    {
        if (durationMs <= 0 || positionMs < 0)
        {
            return Task.CompletedTask;
        }

        return _store.SaveProgressAsync(
            new VodProgress(_profileId, itemKey, positionMs, durationMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ct);
    }

    public Task ClearProgressAsync(string itemKey, CancellationToken ct = default) =>
        _store.ClearProgressAsync(_profileId, itemKey, ct);

    public Task<IReadOnlyList<string>> ListHistoryAsync(VodKind kind, CancellationToken ct = default) =>
        _store.ListHistoryAsync(_profileId, kind, 100, ct);

    public Task SetCategoryLockedAsync(string category, bool locked, CancellationToken ct = default) =>
        _store.SetCategoryLockedAsync(category, locked, ct);

    public Task<IReadOnlySet<string>> ListLockedCategoriesAsync(CancellationToken ct = default) =>
        _store.ListLockedCategoriesAsync(ct);

    public async Task<bool> SetPinAsync(string? pin, CancellationToken ct = default)
    {
        var clean = string.IsNullOrWhiteSpace(pin) ? null : pin.Trim();
        var stored = clean is null ? null : ProfilePin.Hash(clean);
        await _store.SetSettingAsync("pin", stored, ct).ConfigureAwait(false);
        _pin = stored;
        Relock();
        return HasPin;
    }

    public bool TryUnlock(string category, string pin)
    {
        if (!HasPin || !_pinGate.Verify(PinDoor.Category, pin, _pin).Accepted)
        {
            return false;
        }

        _unlocked.Add(category);
        return true;
    }

    /// <summary>Closes every category this session opened, e.g. when the active profile changes.</summary>
    public void Relock()
    {
        _unlocked.Clear();
        _pinGate.Reset(PinDoor.Category);
    }

    public void Unlock(string category) => _unlocked.Add(category);

    public bool IsUnlocked(string category) => !HasPin || _unlocked.Contains(category);

    public async Task RefreshMetadataAsync(VodTitle title, CancellationToken ct = default)
    {
        if (_tmdb is null || !UseMetadata)
        {
            return;
        }

        var result = await _tmdb.FindAsync(title.Name, title.Year, title.Kind, ct).ConfigureAwait(false);
        if (result is null)
        {
            return;
        }

        await _store.SaveMetadataAsync(result with { ItemKey = title.Key.Value }, ct).ConfigureAwait(false);
    }

    private static VodTitle ApplyMetadata(VodTitle title, VodMetadata? metadata)
    {
        if (metadata is null)
        {
            return title;
        }

        return title with
        {
            PosterUrl = metadata.TitleArtUrl ?? title.PosterUrl,
            BackdropUrl = metadata.BackdropUrl ?? title.BackdropUrl,
            Plot = metadata.Overview ?? title.Plot,
            GenresJson = metadata.GenresJson ?? title.GenresJson,
            Rating = metadata.Rating ?? title.Rating,
            Year = metadata.Year ?? title.Year
        };
    }
}

internal static class VodKeyExtensions
{
    internal static VodKind Kind(this VodKey key) => key.NativeId.StartsWith("s:", StringComparison.Ordinal)
        ? VodKind.Series
        : VodKind.Movie;
}
