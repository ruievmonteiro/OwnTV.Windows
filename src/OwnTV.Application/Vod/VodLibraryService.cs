using OwnTV.Core.Domain;
using OwnTV.Core.F2;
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
    PinGate? pinGate = null,
    ISourceRepository? sources = null,
    IXtreamClient? xtream = null)
{
    private readonly IVodQuery _query = query;
    private readonly IVodLibraryStore _store = store;
    private readonly ITmdbVodClient? _tmdb = tmdb;
    private readonly PinGate _pinGate = pinGate ?? new PinGate();
    private IStalkerVodSource? _stalker = stalker;
    private readonly IVodWriter? _writer = writer;
    private readonly ISourceRepository? _sources = sources;
    private readonly IXtreamClient? _xtream = xtream;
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
            _kidsOnly,
            // Only the All-categories library search is global (FTS4); a chosen category,
            // Favorites or History keeps the local LIKE substring search.
            GlobalSearch: string.IsNullOrEmpty(category));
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

    /// <summary>
    /// Resolves one title using the active profile context. A profile switch while the call is
    /// in flight can still change the applied category filter; prefer the explicit-profile
    /// overload when the caller has captured its own context.
    /// </summary>
    public async Task<VodTitle?> GetAsync(VodKey key, CancellationToken ct = default)
        => await GetAsync(key, _profileId, _kidsOnly, ct).ConfigureAwait(false);

    /// <summary>
    /// Resolves one title against an explicit profile context. The kids filter is evaluated with
    /// the captured <paramref name="kidsOnly"/> value, so a profile switch that happens during
    /// the async resolution cannot change what this call returns.
    /// </summary>
    public async Task<VodTitle?> GetAsync(VodKey key, long profileId, bool kidsOnly, CancellationToken ct = default)
    {
        _ = profileId; // reserved: resolution is catalog-only today; kept for symmetry with the profile-explicit favorites API
        var title = await _query.GetAsync(key, ct).ConfigureAwait(false);
        if (title is null || !AdultCategoryClassifier.Allows(kidsOnly, title.CategoryName))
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
        if (seriesKey.NativeId.StartsWith("series:", StringComparison.Ordinal))
        {
            return await ListXtreamEpisodesAsync(seriesKey, ct).ConfigureAwait(false);
        }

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

    private async Task<IReadOnlyList<VodEpisode>> ListXtreamEpisodesAsync(VodKey seriesKey, CancellationToken ct)
    {
        var cached = await _query.ListEpisodesAsync(seriesKey, ct).ConfigureAwait(false);
        var hasCache = cached.Count > 0;
        if (_xtream is null || _writer is null || _sources is null)
        {
            return EpisodeOrder.Sort(cached);
        }

        var source = await _sources.GetAsync(seriesKey.SourceId, ct).ConfigureAwait(false);
        if (source is null ||
            !string.Equals(source.Kind, "xtream", StringComparison.OrdinalIgnoreCase) ||
            !source.SyncSeries ||
            string.IsNullOrWhiteSpace(source.Url) ||
            string.IsNullOrWhiteSpace(source.Username) ||
            string.IsNullOrWhiteSpace(source.Password))
        {
            return EpisodeOrder.Sort(cached);
        }

        var remoteId = seriesKey.NativeId["series:".Length..];
        if (string.IsNullOrWhiteSpace(remoteId))
        {
            return EpisodeOrder.Sort(cached);
        }

        var syncedAt = await _query.GetEpisodesSyncedAtAsync(seriesKey, ct).ConfigureAwait(false);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!VodEpisodeMerge.ShouldRefreshEpisodes(cached.Count, syncedAt, nowMs))
        {
            return EpisodeOrder.Sort(cached);
        }

        var account = new XtreamAccount(
            source.Url,
            source.Username,
            source.Password,
            source.PreferHls,
            source.UserAgent);
        List<XtreamEpisode> fetchedXtream;
        try
        {
            fetchedXtream = (await _xtream.EpisodesAsync(account, remoteId, ct).ConfigureAwait(false)).ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            if (hasCache) return EpisodeOrder.Sort(cached);
            throw;
        }

        var incoming = ConvertXtreamEpisodes(
            seriesKey,
            account,
            fetchedXtream,
            await GetSeriesArtAsync(seriesKey, ct).ConfigureAwait(false));
        if (incoming.Count == 0)
        {
            return EpisodeOrder.Sort(cached);
        }

        var plan = VodEpisodeMerge.Plan(cached, incoming);
        var upserts = plan.Inserts.Concat(plan.Updates).ToArray();
        if (upserts.Length > 0)
        {
            await _writer.UpsertEpisodesAsync(seriesKey.SourceId, upserts, ct).ConfigureAwait(false);
        }

        if (plan.DeleteIds.Count > 0)
        {
            await _writer.DeleteEpisodesAsync(seriesKey, plan.DeleteIds, ct).ConfigureAwait(false);
        }

        await _writer.MarkEpisodesSyncedAsync(seriesKey, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ct).ConfigureAwait(false);
        var refreshed = await _query.ListEpisodesAsync(seriesKey, ct).ConfigureAwait(false);
        return EpisodeOrder.Sort(refreshed);
    }

    private static List<VodEpisode> ConvertXtreamEpisodes(
        VodKey seriesKey,
        XtreamAccount account,
        IReadOnlyList<XtreamEpisode> episodes,
        HashSet<string> showArt)
    {
        var uses = episodes
            .Select(episode => episode.ImageUrl)
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .GroupBy(url => url!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        var converted = new List<VodEpisode>();
        foreach (var episode in episodes)
        {
            if (string.IsNullOrWhiteSpace(episode.Id)) continue;

            var stillUrl = episode.ImageUrl;
            if (stillUrl is not null &&
                (uses.GetValueOrDefault(stillUrl) > 1 || showArt.Contains(stillUrl)))
            {
                stillUrl = null;
            }

            converted.Add(new VodEpisode(
                "e:" + episode.Id.Trim(),
                seriesKey,
                Math.Max(1, episode.SeasonNumber),
                Math.Max(1, episode.EpisodeNumber),
                episode.Title.Trim(),
                XtreamUrl.Episode(account, episode.Id.Trim(), episode.ContainerExtension),
                stillUrl,
                null,
                null,
                episode.AirDateMs is { } at
                    ? DateTimeOffset.FromUnixTimeMilliseconds(at).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                    : null));
        }

        return converted;
    }

    private async Task<HashSet<string>> GetSeriesArtAsync(VodKey seriesKey, CancellationToken ct)
    {
        var title = await _query.GetAsync(seriesKey, ct).ConfigureAwait(false);
        return new HashSet<string>(StringComparer.Ordinal)
        {
            title?.PosterUrl ?? string.Empty,
            title?.BackdropUrl ?? string.Empty,
        }.Where(value => value.Length > 0).ToHashSet(StringComparer.Ordinal);
    }

    public Task<bool> IsFavoriteAsync(VodKey key, CancellationToken ct = default) =>
        IsFavoriteAsync(key, _profileId, ct);

    public Task SetFavoriteAsync(VodTitle title, bool favorite, CancellationToken ct = default) =>
        _store.SetFavoriteAsync(_profileId, title.Kind, title.Key.Value, favorite, ct);

    /// <summary>
    /// Checks if a VOD item is a favorite for an explicit profile. Unlike the overload without
    /// a profile id, this cannot be redirected by a profile switch that happens mid-flight.
    /// </summary>
    public async Task<bool> IsFavoriteAsync(VodKey key, long profileId, CancellationToken ct = default)
    {
        // Authoritative kind comes from catalog row, never from NativeId shape.
        var title = await _query.GetAsync(key, ct).ConfigureAwait(false);
        if (title is null)
        {
            return false;
        }

        var favorites = await _store.ListFavoritesAsync(profileId, title.Kind, ct).ConfigureAwait(false);
        return favorites.Contains(title.Key.Value);
    }

    /// <summary>
    /// Sets the favorite state for a VOD item for an explicit profile. The write targets the
    /// given profile even when the active profile changes while the call is in progress.
    /// </summary>
    public Task SetFavoriteAsync(VodTitle title, bool favorite, long profileId, CancellationToken ct = default) =>
        _store.SetFavoriteAsync(profileId, title.Kind, title.Key.Value, favorite, ct);

    public Task SetHiddenAsync(VodTitle title, bool hidden, CancellationToken ct = default) =>
        _store.SetHiddenAsync(_profileId, title.Key.Value, hidden, ct);

    public Task RecordHistoryAsync(VodTitle title, CancellationToken ct = default) =>
        RecordHistoryAsync(title, _profileId, ct);

    /// <summary>
    /// Records watch history for an explicit profile. Playback captures its profile when it starts
    /// (Core's <c>playingProfileId</c>): a profile switch during URL resolution must not redirect
    /// the history row into the newly active profile.
    /// </summary>
    public Task RecordHistoryAsync(VodTitle title, long profileId, CancellationToken ct = default) =>
        _store.RecordHistoryAsync(profileId, title.Kind, title.Key.Value, ct);

    public Task<long> GetResumeSecondsAsync(string itemKey, CancellationToken ct = default) =>
        GetResumeSecondsAsync(itemKey, _profileId, ct);

    /// <summary>Reads the resume point of an explicit profile, immune to a mid-flight profile switch.</summary>
    public async Task<long> GetResumeSecondsAsync(string itemKey, long profileId, CancellationToken ct = default)
    {
        var progress = await _store.GetProgressAsync(profileId, itemKey, ct).ConfigureAwait(false);
        return progress is null || progress.DurationMs <= 0 || progress.PositionMs < 10_000
            ? 0
            : progress.PositionMs / 1000;
    }

    public Task SaveProgressAsync(string itemKey, long positionMs, long durationMs, CancellationToken ct = default) =>
        SaveProgressAsync(itemKey, positionMs, durationMs, _profileId, ct);

    /// <summary>
    /// Saves progress for an explicit profile. Playback progress callbacks captured their profile at
    /// play start, so a switch during playback cannot stamp one profile's position onto another's
    /// resume row (Core drops such saves; writing to the captured profile preserves the watcher's
    /// own progress without ever touching the new profile's).
    /// </summary>
    public Task SaveProgressAsync(string itemKey, long positionMs, long durationMs, long profileId, CancellationToken ct = default)
    {
        if (durationMs <= 0 || positionMs < 0)
        {
            return Task.CompletedTask;
        }

        return _store.SaveProgressAsync(
            new VodProgress(profileId, itemKey, positionMs, durationMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ct);
    }

    public Task ClearProgressAsync(string itemKey, CancellationToken ct = default) =>
        ClearProgressAsync(itemKey, _profileId, ct);

    /// <summary>Clears progress for an explicit profile (see <see cref="SaveProgressAsync(string,long,long,long,CancellationToken)"/>).</summary>
    public Task ClearProgressAsync(string itemKey, long profileId, CancellationToken ct = default) =>
        _store.ClearProgressAsync(profileId, itemKey, ct);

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
