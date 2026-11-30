using System.Text.Json;
using System.Text.Json.Serialization;

namespace OwnTV.Core.Sports;

public enum MinQuality
{
    ANY = 0,
    HD = 2,
    FHD = 3,
    UHD = 4,
}

public enum AutoRebuild
{
    H1,
    H2,
    H4,
    H8,
    APP_START,
    MANUAL,
}

public enum GoalAlertKind
{
    GOALS,
    KICKOFF_FULL_TIME,
    HALF_TIME,
    RED_CARDS,
}

public sealed record FollowedTeam(
    Sport Sport,
    string Id,
    string Name,
    string Abbreviation = "",
    string? League = null)
{
    [JsonIgnore]
    public string Key => SportPaths.Path(Sport) + "/" + Id;

    [JsonIgnore]
    public string? LeagueName =>
        string.IsNullOrWhiteSpace(League) || League == "cricket/all" ? null : League;
}

public sealed record RememberedChannel(string Name, string? Country = null);

public sealed record Played(
    string Name,
    string Abbreviation = "",
    int Count = 0,
    string? Key = null);

public sealed record GoalAlerts(
    bool Enabled = false,
    bool WhenClosed = false,
    IReadOnlyList<GoalAlertKind>? Kinds = null,
    bool MyTeams = true,
    bool FollowedLeagues = false,
    bool LiveCard = true)
{
    [JsonIgnore]
    public IReadOnlyList<GoalAlertKind> EffectiveKinds =>
        Kinds is { Count: > 0 } kinds ? kinds : new[] { GoalAlertKind.GOALS, GoalAlertKind.KICKOFF_FULL_TIME };
}

/// <summary>
/// One profile's Sports settings. The JSON keys match OwnTV Core's <c>sports_config_&lt;id&gt;</c>
/// blob so a value can travel in a Core-shaped backup without changing <c>backup.json</c> v28.
/// </summary>
[JsonConverter(typeof(SportsConfigJson))]
public sealed record SportsConfig
{
    public static readonly IReadOnlyList<int> LiveRefreshChoices = new[] { 30, 60, 90, 120 };
    public static readonly IReadOnlyList<int> ReminderLeadChoices = new[] { 5, 10, 15, 30 };
    public static readonly IReadOnlyList<int> CalendarRefreshChoices = new[]
        { 1, 2, 3, 4, 5, 6, 7, 10, 14, 21, 30 };
    public const int MaxPlayed = 60;

    [JsonPropertyName("leagues")]
    public IReadOnlyList<string> Leagues { get; init; } = Array.Empty<string>();

    [JsonPropertyName("allSports")]
    public bool AllSports { get; init; }

    [JsonPropertyName("sportOrder")]
    public IReadOnlyList<string> SportOrder { get; init; } = Array.Empty<string>();

    [JsonPropertyName("autoRebuild")]
    public AutoRebuild AutoRebuild { get; init; } = AutoRebuild.H4;

    [JsonPropertyName("teams")]
    public IReadOnlyList<FollowedTeam> Teams { get; init; } = Array.Empty<FollowedTeam>();

    [JsonPropertyName("languages")]
    public IReadOnlyList<string>? Languages { get; init; }

    [JsonPropertyName("countries")]
    public IReadOnlyList<string> Countries { get; init; } = Array.Empty<string>();

    [JsonPropertyName("minQuality")]
    public MinQuality MinQuality { get; init; } = MinQuality.ANY;

    [JsonPropertyName("onlyConfirmed")]
    public bool OnlyConfirmed { get; init; }

    [JsonPropertyName("strict")]
    public bool Strict { get; init; } = true;

    [JsonPropertyName("sources")]
    public IReadOnlyList<long> SourceIds { get; init; } = Array.Empty<long>();

    [JsonPropertyName("rememberFilters")]
    public bool RememberFilters { get; init; }

    [JsonPropertyName("spoilerFree")]
    public bool SpoilerFree { get; init; }

    [JsonPropertyName("scoreInInfoBar")]
    public bool ScoreInInfoBar { get; init; } = true;

    [JsonPropertyName("liveRefreshSeconds")]
    public int LiveRefreshSeconds { get; init; } = 30;

    [JsonPropertyName("showLikely")]
    public bool ShowLikely { get; init; } = true;

    [JsonPropertyName("channels")]
    public IReadOnlyDictionary<string, RememberedChannel> Channels { get; init; } =
        new Dictionary<string, RememberedChannel>(StringComparer.Ordinal);

    [JsonPropertyName("alerts")]
    public GoalAlerts Alerts { get; init; } = new();

    [JsonPropertyName("reminderLead")]
    public int ReminderLeadMinutes { get; init; } = 10;

    [JsonPropertyName("calendarRefreshDays")]
    public int CalendarRefreshDays { get; init; } = 7;

    [JsonPropertyName("played")]
    public SportsPlayed Played { get; init; } = new();

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public SportsConfig With(
        IReadOnlyList<string>? leagues = null,
        bool? allSports = null,
        IReadOnlyList<string>? sportOrder = null,
        AutoRebuild? autoRebuild = null,
        IReadOnlyList<FollowedTeam>? teams = null,
        IReadOnlyList<string>? languages = null,
        IReadOnlyList<string>? countries = null,
        MinQuality? minQuality = null,
        bool? onlyConfirmed = null,
        bool? strict = null,
        IReadOnlyList<long>? sourceIds = null,
        bool? rememberFilters = null,
        bool? spoilerFree = null,
        bool? scoreInInfoBar = null,
        int? liveRefreshSeconds = null,
        bool? showLikely = null,
        IReadOnlyDictionary<string, RememberedChannel>? channels = null,
        GoalAlerts? alerts = null,
        int? reminderLeadMinutes = null,
        int? calendarRefreshDays = null,
        SportsPlayed? played = null) => new()
    {
        Leagues = leagues ?? Leagues,
        AllSports = allSports ?? AllSports,
        SportOrder = sportOrder ?? SportOrder,
        AutoRebuild = autoRebuild ?? AutoRebuild,
        Teams = teams ?? Teams,
        Languages = languages ?? Languages,
        Countries = countries ?? Countries,
        MinQuality = minQuality ?? MinQuality,
        OnlyConfirmed = onlyConfirmed ?? OnlyConfirmed,
        Strict = strict ?? Strict,
        SourceIds = sourceIds ?? SourceIds,
        RememberFilters = rememberFilters ?? RememberFilters,
        SpoilerFree = spoilerFree ?? SpoilerFree,
        ScoreInInfoBar = scoreInInfoBar ?? ScoreInInfoBar,
        LiveRefreshSeconds = liveRefreshSeconds ?? LiveRefreshSeconds,
        ShowLikely = showLikely ?? ShowLikely,
        Channels = channels ?? Channels,
        Alerts = alerts ?? Alerts,
        ReminderLeadMinutes = reminderLeadMinutes ?? ReminderLeadMinutes,
        CalendarRefreshDays = calendarRefreshDays ?? CalendarRefreshDays,
        Played = played ?? Played,
    };

    public IReadOnlyList<Sport> OrderedSports() => Enum.GetValues<Sport>()
        .OrderBy(sport =>
        {
            var path = SportPaths.Path(sport);
            var index = SportOrder
                .Select((value, position) => (value, position))
                .FirstOrDefault(pair => string.Equals(pair.value, path, StringComparison.OrdinalIgnoreCase))
                .position;
            return SportOrder.Any(value => string.Equals(value, path, StringComparison.OrdinalIgnoreCase))
                ? index
                : SportOrder.Count + (int)sport;
        })
        .ToArray();

    public IReadOnlyList<string> FollowedLeagues() => AllSports
        ? SportsCatalog.Leagues.Select(league => league.Key).Distinct(StringComparer.Ordinal).ToArray()
        : Leagues.Where(SportsCatalog.IsKnownKey).Distinct(StringComparer.Ordinal).ToArray();

    public IReadOnlyList<string> PreferredLanguages(string appLanguage)
    {
        if (Languages is { Count: > 0 })
        {
            return Languages;
        }

        var parts = appLanguage.Split('-', StringSplitOptions.RemoveEmptyEntries);
        var code = parts.Length > 0 ? parts[0].ToUpperInvariant() : "EN";
        return new[] { code.Length == 2 ? code : "EN" };
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static SportsConfig FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new SportsConfig();
        }

        SportsConfig parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<SportsConfig>(json, Json) ?? new SportsConfig();
        }
        catch (JsonException)
        {
            return new SportsConfig();
        }

        var leagues = parsed.Leagues
            .Where(SportsCatalog.IsKnownKey)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var sportOrder = parsed.SportOrder
            .Select(SportPaths.FromPath)
            .Where(sport => sport.HasValue)
            .Select(sport => SportPaths.Path(sport!.Value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var teams = parsed.Teams
            .Where(team => !string.IsNullOrWhiteSpace(team.Id) && Enum.IsDefined(team.Sport))
            .Where(team => string.IsNullOrWhiteSpace(team.League) ||
                SportsCatalog.Find(team.League)?.Sport == team.Sport)
            .GroupBy(team => team.Key, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        var countries = parsed.Countries
            .Where(country => country.Length == 2 && country.All(char.IsAsciiLetterUpper))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var sources = parsed.SourceIds.Where(id => id > 0).Distinct().ToArray();
        var languages = parsed.Languages?
            .Where(code => code.Length == 2 && code.All(char.IsAsciiLetterUpper))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var channels = parsed.Channels
            .Where(pair => SportsCatalog.IsKnownKey(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value.Name))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var alerts = parsed.Alerts with
        {
            Kinds = parsed.Alerts.Kinds?
                .Where(Enum.IsDefined)
                .Distinct()
                .ToArray(),
        };
        var played = new SportsPlayed(
            parsed.Played.Teams
                .Where(item => item.Count > 0 && !string.IsNullOrWhiteSpace(item.Name))
                .OrderByDescending(item => item.Count)
                .Take(MaxPlayed)
                .ToArray(),
            parsed.Played.Leagues
                .Where(item => item.Count > 0 && !string.IsNullOrWhiteSpace(item.Name))
                .OrderByDescending(item => item.Count)
                .Take(MaxPlayed)
                .ToArray());

        return parsed with
        {
            Leagues = leagues,
            SportOrder = sportOrder,
            Teams = teams,
            Countries = countries,
            SourceIds = sources,
            Languages = languages,
            Channels = channels,
            Alerts = alerts,
            Played = played,
            LiveRefreshSeconds = parsed.LiveRefreshSeconds is >= 30 and <= 120 &&
                LiveRefreshChoices.Contains(parsed.LiveRefreshSeconds)
                ? parsed.LiveRefreshSeconds
                : 30,
            ReminderLeadMinutes = ReminderLeadChoices.Contains(parsed.ReminderLeadMinutes)
                ? parsed.ReminderLeadMinutes
                : 10,
            CalendarRefreshDays = CalendarRefreshChoices.Contains(parsed.CalendarRefreshDays)
                ? parsed.CalendarRefreshDays
                : 7,
            MinQuality = Enum.IsDefined(parsed.MinQuality) ? parsed.MinQuality : MinQuality.ANY,
            AutoRebuild = Enum.IsDefined(parsed.AutoRebuild) ? parsed.AutoRebuild : AutoRebuild.H4,
        };
    }
}

public sealed record SportsPlayed(
    IReadOnlyList<Played> Teams,
    IReadOnlyList<Played> Leagues)
{
    public SportsPlayed() : this(Array.Empty<Played>(), Array.Empty<Played>())
    {
    }
}
