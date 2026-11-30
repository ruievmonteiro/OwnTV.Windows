using OwnTV.Core.Sports;

namespace OwnTV.Application.Sports;

/// <summary>
/// Application-level orchestration for the Sports hub. The source, stores and notification sink are
/// ports; no WPF, mpv, ESPN key, login or background service is involved.
/// </summary>
public sealed class SportsService : IDisposable
{
    private readonly ISportsSource _source;
    private readonly ISportsConfigStore _configStore;
    private readonly ISportsCacheStore _cacheStore;
    private readonly ISportsNotifier _notifier;
    private readonly ISportsChannelSource _channels;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _gate = new();
    private readonly HashSet<SportsDemand> _demands = new();
    private Timer? _timer;
    private SportsConfig _config = new();
    private SportsBoard _board = SportsBoard.Empty;
    private Dictionary<string, AlertSnapshot> _snapshots = new(StringComparer.Ordinal);
    private Dictionary<DateOnly, IReadOnlyList<Match>> _calendar = new();
    private int _profileId = 1;
    private string _language = "EN-US";
    private bool _disposed;
    private bool _initialized;
    private bool _enabled = true;

    public SportsService(
        ISportsSource source,
        ISportsConfigStore configStore,
        ISportsCacheStore cacheStore,
        ISportsNotifier notifier,
        ISportsChannelSource channels)
    {
        _source = source;
        _configStore = configStore;
        _cacheStore = cacheStore;
        _notifier = notifier;
        _channels = channels;
    }

    public event EventHandler? Changed;

    public SportsConfig Config => _config;
    public SportsBoard Board => _board;
    public bool Enabled => _enabled;
    public SportsStatus Status { get; private set; } = new(false, null, null, false, Array.Empty<string>());

    /// <summary>Suspends refresh and hides the hub without touching config, cache or alerts.</summary>
    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_enabled == enabled)
            {
                return;
            }

            _enabled = enabled;
        }

        if (enabled)
        {
            Schedule();
        }
        else
        {
            Timer? previous;
            lock (_gate)
            {
                previous = _timer;
                _timer = null;
            }

            previous?.Dispose();
        }

        RaiseChanged();
    }

    public void SetContext(int profileId, string language)
    {
        _profileId = profileId > 0 ? profileId : 1;
        _language = string.IsNullOrWhiteSpace(language) ? "EN-US" : language;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        _config = await _configStore.LoadAsync(_profileId, ct).ConfigureAwait(false);
        _board = SportsRules.Prune(
            await _cacheStore.LoadBoardAsync(ct).ConfigureAwait(false),
            NowMs);
        _snapshots = await _cacheStore.LoadAlertsAsync(ct).ConfigureAwait(false);
        _initialized = true;
        RaiseChanged();
    }

    public async Task<SportsConfig> SaveConfigAsync(SportsConfig config, CancellationToken ct = default)
    {
        var sanitized = SportsConfig.FromJson(config.ToJson());
        await _configStore.SaveAsync(_profileId, sanitized, ct).ConfigureAwait(false);
        _config = sanitized;
        if (_demands.Count > 0)
        {
            await RefreshAsync(true, ct).ConfigureAwait(false);
        }
        else
        {
            RaiseChanged();
        }

        return sanitized;
    }

    public async Task RefreshAsync(bool force = false, CancellationToken ct = default)
    {
        if (!_enabled || !_initialized || _profileId <= 0)
        {
            return;
        }

        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = NowMs;
            if (!force && _board.RebuiltAtMs.HasValue &&
                now - _board.RebuiltAtMs.Value < Math.Max(10_000, _config.LiveRefreshSeconds * 1000))
            {
                return;
            }

            Status = Status with { Loading = true, Error = null };
            var followed = _config.FollowedLeagues()
                .Select(SportsCatalog.Find)
                .Where(league => league is not null)
                .Select(league => league!)
                .ToArray();
            var today = DateOnly.FromDateTime(DateTime.Now);
            var tomorrow = today.AddDays(1);
            var jobs = followed
                .SelectMany(league => new[] { today, tomorrow }.Select(day => (League: league, Day: day)))
                .ToArray();
            var results = await RunBoundedAsync(
                    jobs,
                    async job => (
                        job.League.Key,
                        job.Day,
                        await _source.ScoreboardAsync(job.League, job.Day, ct).ConfigureAwait(false)),
                    ct)
                .ConfigureAwait(false);

            var nextToday = new Dictionary<string, IReadOnlyList<Match>>(StringComparer.Ordinal);
            var nextTomorrow = new Dictionary<string, IReadOnlyList<Match>>(StringComparer.Ordinal);
            foreach (var (leagueKey, day, matches) in results)
            {
                var target = day == today ? nextToday : nextTomorrow;
                target[leagueKey] = matches;
            }

            var mergedToday = Merge(_board.Today, nextToday);
            var mergedTomorrow = Merge(_board.Tomorrow, nextTomorrow);
            var failing = followed
                .Where(league => !nextToday.ContainsKey(league.Key) && !nextTomorrow.ContainsKey(league.Key))
                .Select(league => league.Key)
                .ToArray();
            _board = SportsRules.Prune(new SportsBoard(
                mergedToday,
                mergedTomorrow,
                _board.Summaries,
                _board.Standings,
                _board.Rankings,
                failing,
                _board.Paused,
                now,
                _config.FollowedLeagues().ToArray(),
                _board.EndedAt), now);
            await _cacheStore.SaveBoardAsync(_board, ct).ConfigureAwait(false);
            Status = new SportsStatus(false, null, now, _board.Paused, failing);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Status = new SportsStatus(false, ex.Message, null, _board.Paused, _board.Failing);
        }
        finally
        {
            _refreshLock.Release();
            RaiseChanged();
            Schedule();
        }
    }

    private static Dictionary<string, IReadOnlyList<Match>> Merge(
        IReadOnlyDictionary<string, IReadOnlyList<Match>> old,
        IReadOnlyDictionary<string, IReadOnlyList<Match>> fresh)
    {
        var merged = new Dictionary<string, IReadOnlyList<Match>>(old, StringComparer.Ordinal);
        foreach (var (key, matches) in fresh)
        {
            merged[key] = matches;
        }

        return merged;
    }

    private static async Task<IReadOnlyList<TResult>> RunBoundedAsync<TSource, TResult>(
        IEnumerable<TSource> source,
        Func<TSource, Task<TResult>> work,
        CancellationToken ct,
        int maxParallel = 4)
    {
        using var gate = new SemaphoreSlim(maxParallel, maxParallel);
        var tasks = source.Select(async item =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await work(item).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public IReadOnlyList<Match> HubMatches(long? nowMs = null)
    {
        if (!_enabled)
        {
            return Array.Empty<Match>();
        }

        var now = nowMs ?? NowMs;
        return _board.Matches
            .Where(match => _config.FollowedLeagues().Contains(match.LeagueKey))
            .Where(match => SportsRules.Keeps(match, now))
            .OrderBy(match => match.State == MatchState.IN ? 0 : 1)
            .ThenBy(match => match.StartMs)
            .ToArray();
    }

    public IReadOnlyList<Match> HomeRow(long? nowMs = null) =>
        _enabled ? SportsRules.HomeRow(_board, _config, nowMs ?? NowMs) : Array.Empty<Match>();

    public async Task<MatchSummary?> MatchAsync(Match match, CancellationToken ct = default)
    {
        if (!_enabled)
        {
            return null;
        }

        if (_board.Summaries.TryGetValue(match.Key, out var cached))
        {
            return cached;
        }

        var summary = await _source.SummaryAsync(match, ct).ConfigureAwait(false);
        if (summary is null)
        {
            return null;
        }

        var summaries = new Dictionary<string, MatchSummary>(_board.Summaries, StringComparer.Ordinal)
        {
            [match.Key] = summary,
        };
        _board = _board with { Summaries = summaries };
        await _cacheStore.SaveBoardAsync(_board, ct).ConfigureAwait(false);
        RaiseChanged();
        return summary;
    }

    public async Task<IReadOnlyList<Match>> CalendarAsync(DateOnly month, CancellationToken ct = default)
    {
        if (!_enabled)
        {
            return Array.Empty<Match>();
        }

        if (_calendar.TryGetValue(month, out var cached))
        {
            return cached;
        }

        var saved = await _cacheStore.LoadMonthAsync(CalendarKey, month, ct).ConfigureAwait(false);
        var due = SportsRules.CalendarDue(
            saved?.SavedAtMs,
            month,
            DateOnly.FromDateTime(DateTime.Now),
            month,
            _config.CalendarRefreshDays,
            _config.FollowedLeagues().Contains(SportsCatalog.CricketAll));
        if (saved is not null && !due)
        {
            _calendar[month] = saved.Matches;
            return saved.Matches;
        }

        var leagues = _config.FollowedLeagues()
            .Select(SportsCatalog.Find)
            .Where(league => league is not null && league.Sport != Sport.CRICKET)
            .Select(league => league!)
            .ToArray();
        var months = await RunBoundedAsync(
                leagues,
                league => _source.MonthAsync(league, month, ct),
                ct)
            .ConfigureAwait(false);
        var matches = months.SelectMany(rows => rows)
            .Concat(_board.Matches.Where(match =>
            {
                var matchDate = DateOnly.FromDateTime(
                    DateTimeOffset.FromUnixTimeMilliseconds(match.StartMs).UtcDateTime);
                var start = new DateOnly(
                    matchDate.Year,
                    matchDate.Month,
                    1);
                var requested = new DateOnly(month.Year, month.Month, 1);
                return start == requested || start.AddMonths(1) == requested ||
                    start.AddMonths(-1) == requested;
            }))
            .GroupBy(match => match.Key, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(match => match.State == MatchState.IN).First())
            .OrderBy(match => match.StartMs)
            .ToArray();
        var value = new CalendarMonth(month, matches, saved?.SeasonStartMs, true, NowMs);
        await _cacheStore.SaveMonthAsync(CalendarKey, value, ct).ConfigureAwait(false);
        _calendar[month] = matches;
        return matches;
    }

    private const string CalendarKey = "calendar/all";

    public async Task<IReadOnlyList<LeagueCard>> LeagueCardsAsync(CancellationToken ct = default)
    {
        if (!_enabled)
        {
            return Array.Empty<LeagueCard>();
        }

        var now = NowMs;
        var cards = SportsRules.LeagueCards(_board, _board.Summaries, now).ToList();
        foreach (var card in cards.Where(card => card.Next is null && card.Leader is null).Take(8))
        {
            var standings = await _source.StandingsAsync(card.League, ct).ConfigureAwait(false);
            if (standings is not null)
            {
                var table = new Dictionary<string, StandingsTable>(_board.Standings, StringComparer.Ordinal)
                {
                    [card.League.Key] = standings,
                };
                _board = _board with { Standings = table };
            }
        }

        return SportsRules.LeagueCards(_board, _board.Summaries, now);
    }

    public async Task<IReadOnlyList<FollowedTeam>> SearchTeamsAsync(
        string query,
        CancellationToken ct = default)
    {
        if (!_enabled || query.Length < 2)
        {
            return Array.Empty<FollowedTeam>();
        }

        var leagues = _config.OrderedSports()
            .SelectMany(sport => SportsCatalog.LeaguesOf(sport))
            .DistinctBy(league => league.Key)
            .ToArray();
        var teams = await RunBoundedAsync(
                leagues,
                async league => (league, await _source.TeamsAsync(league, ct).ConfigureAwait(false)),
                ct)
            .ConfigureAwait(false);
        return teams
            .SelectMany(pair => pair.Item2.Select(team => (
                pair.league,
                team,
                followed: new FollowedTeam(pair.league.Sport, team.Id, team.Name, team.Abbreviation, pair.league.Name))))
            .Where(row => SportsRules.NameMatches(row.team.Name, query) ||
                SportsRules.NameMatches(row.team.ShortName, query))
            .GroupBy(row => row.followed.Key, StringComparer.Ordinal)
            .Select(group => group.First().followed)
            .Take(30)
            .ToArray();
    }

    public async Task<IReadOnlyList<WatchOption>> WatchOptionsAsync(
        Match match,
        CancellationToken ct = default)
    {
        if (!_enabled)
        {
            return Array.Empty<WatchOption>();
        }

        var now = NowMs;
        if (SportsRules.Watch(match, now, _board.EndedAt.GetValueOrDefault(match.Key)) !=
            SportsRules.WatchResult.Open)
        {
            return Array.Empty<WatchOption>();
        }

        var channels = await _channels.ListAsync(
            match.StartMs - SportsRules.WatchBeforeMs,
            match.StartMs + SportsRules.AssumedLengthMs + SportsRules.WatchAfterMs,
            ct).ConfigureAwait(false);
        var names = SportsCatalog.CompetitionNames(match);
        var teams = new[] { match.Home?.Name, match.Away?.Name, match.Home?.ShortName, match.Away?.ShortName }
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToArray();
        var options = new List<WatchOption>();
        foreach (var channel in channels)
        {
            var portable = SportsRules.PortableKey(channel.Name);
            var guide = channel.IsGuideMatch &&
                names.Any(name => SportsRules.NameMatches(channel.GuideTitle ?? string.Empty, name));
            var eventMatch = teams.Length == 2 && teams.All(name =>
                SportsRules.NameMatches(portable, name));
            var remembered = _config.Channels.Values.Any(facet =>
                SportsRules.PortableKey(facet.Name) == portable &&
                (facet.Country is null || facet.Country == channel.Country));
            var likely = names.Any(name => SportsRules.NameMatches(portable, name));
            var tier = guide ? WatchTier.GUIDE
                : eventMatch ? WatchTier.EVENT
                : remembered ? WatchTier.REMEMBERED
                : likely ? WatchTier.LIKELY
                : (WatchTier?)null;
            if (tier.HasValue)
            {
                options.Add(new WatchOption(channel, tier.Value));
            }
        }

        return SportsRules.RankWatch(
            options,
            _config,
            _config.PreferredLanguages(_language));
    }

    public async Task CheckAlertsAsync(CancellationToken ct = default)
    {
        if (!_enabled || !_initialized)
        {
            return;
        }

        var alerts = new List<MatchAlert>();
        foreach (var match in _board.Matches.Where(match => SportsRules.Wants(match, _config)))
        {
            var before = _snapshots.TryGetValue(match.Key, out var snapshot) ? snapshot : null;
            alerts.AddRange(SportsRules.Diff(before, match, _config, _language));
            _snapshots[match.Key] = AlertSnapshot.From(match);
        }

        foreach (var alert in alerts)
        {
            _notifier.Notify(alert);
        }

        if (alerts.Count > 0 || _snapshots.Count > 0)
        {
            await _cacheStore.SaveAlertsAsync(_snapshots, ct).ConfigureAwait(false);
        }
    }

    public IDisposable Activate(SportsDemand demand)
    {
        lock (_gate)
        {
            _demands.Add(demand);
        }

        Schedule();
        return new Subscription(this, demand);
    }

    private void Deactivate(SportsDemand demand)
    {
        lock (_gate)
        {
            _demands.Remove(demand);
        }

        Schedule();
    }

    private void Schedule()
    {
        if (_disposed || !_enabled)
        {
            return;
        }

        Timer? previous;
        lock (_gate)
        {
            previous = _timer;
            _timer = null;
            if (_demands.Count == 0)
            {
                return;
            }

            var period = Math.Max(10, _config.LiveRefreshSeconds) * 1000;
            _timer = new Timer(
                _ => _ = RefreshAsync(),
                null,
                period,
                Timeout.Infinite);
        }

        previous?.Dispose();
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            _demands.Clear();
        }

        _refreshLock.Dispose();
    }

    private sealed class Subscription : IDisposable
    {
        private SportsService? _owner;
        private readonly SportsDemand _demand;

        internal Subscription(SportsService owner, SportsDemand demand)
        {
            _owner = owner;
            _demand = demand;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Deactivate(_demand);
        }
    }
}
