namespace OwnTV.Core.Sports;

/// <summary>Read-only public ESPN access. Implementations must never send credentials or use a relay.</summary>
public interface ISportsSource
{
    Task<IReadOnlyList<Match>> ScoreboardAsync(League league, DateOnly day, CancellationToken ct = default);

    Task<IReadOnlyList<Match>> MonthAsync(League league, DateOnly month, CancellationToken ct = default);

    Task<MatchSummary?> SummaryAsync(Match match, CancellationToken ct = default);

    Task<StandingsTable?> StandingsAsync(League league, CancellationToken ct = default);

    Task<Ranking?> RankingsAsync(League league, CancellationToken ct = default);

    Task<IReadOnlyList<Team>> TeamsAsync(League league, CancellationToken ct = default);
}

public interface ISportsConfigStore
{
    Task<SportsConfig> LoadAsync(int profileId, CancellationToken ct = default);

    Task SaveAsync(int profileId, SportsConfig config, CancellationToken ct = default);
}

public interface ISportsCacheStore
{
    Task<SportsBoard> LoadBoardAsync(CancellationToken ct = default);

    Task SaveBoardAsync(SportsBoard board, CancellationToken ct = default);

    Task<CalendarMonth?> LoadMonthAsync(string leagueKey, DateOnly month, CancellationToken ct = default);

    Task SaveMonthAsync(string leagueKey, CalendarMonth month, CancellationToken ct = default);

    Task<Dictionary<string, AlertSnapshot>> LoadAlertsAsync(CancellationToken ct = default);

    Task SaveAlertsAsync(IReadOnlyDictionary<string, AlertSnapshot> alerts, CancellationToken ct = default);
}

/// <summary>Local, in-app notification sink. No background service and no notification server.</summary>
public interface ISportsNotifier
{
    void Notify(MatchAlert alert);
}

public interface ISportsChannelSource
{
    Task<IReadOnlyList<SportsChannel>> ListAsync(long matchesBeforeMs, long matchesAfterMs, CancellationToken ct = default);
}

public sealed record SportsStatus(
    bool Loading,
    string? Error,
    long? UpdatedAtMs,
    bool Paused,
    IReadOnlyList<string> Failing);
