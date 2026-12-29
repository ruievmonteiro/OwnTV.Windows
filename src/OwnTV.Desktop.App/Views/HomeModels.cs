using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Sports;
using OwnTV.Desktop.App.Localization;

namespace OwnTV.Desktop.App.Views;

/// <summary>Hero content built from real catalog and EPG data.</summary>
public sealed record HomeHero(
    string Eyebrow,
    string Title,
    string Metadata,
    string Synopsis,
    LogoRequest Logo,
    Channel? Channel,
    string? Category,
    int Index,
    VodTitle? Vod = null,
    VodEpisode? Episode = null,
    string? TrailerKey = null,
    string? TrailerUrl = null,
    bool Favorite = false,
    string? BackdropUrl = null,
    string? LogoUrl = null,
    int TrendingRank = 0)
{
    public bool HasTrailer => !string.IsNullOrWhiteSpace(TrailerUrl);
}

/// <summary>One 16:9 tile in the Home carousel.</summary>
public sealed record RecentChannel(
    Channel Channel,
    string Name,
    string Category,
    string WatchedText,
    LogoRequest Logo);

/// <summary>Binding-friendly tile for the Home live-sports row.</summary>
public sealed record HomeSportsCard(Match Match, string Title, string Status);

/// <summary>Binding-friendly VOD tile for the two Home library rows.</summary>
public sealed class HomeVodCard
{
    private readonly bool _showResume;

    public HomeVodCard(HomeVodTile tile, bool showResume = false)
    {
        Tile = tile;
        ResumeSeconds = tile.ResumeSeconds;
        Progress = tile.Progress;
        _showResume = showResume;
        Logo = new LogoRequest(tile.ImageUrl, tile.Name);
    }

    public HomeVodTile Tile { get; }

    /// <summary>Line under the card: resume time for History, year/genre for Favorites.</summary>
    public string Caption => _showResume ? ResumeText : Subtitle;

    public string Name => Tile.Name;

    public string Subtitle => Tile.Subtitle;

    public bool HasRating => Tile.Title.Rating is > 0;

    public string RatingText => HasRating
        ? string.Format(System.Globalization.CultureInfo.InvariantCulture, "★ {0:F1}", Tile.Title.Rating!.Value)
        : string.Empty;

    /// <summary>Plain score without the star glyph, for chips that draw their own star icon (MoviesView poster chip).</summary>
    public string RatingValueText => HasRating
        ? string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:F1}", Tile.Title.Rating!.Value)
        : string.Empty;

    public double Progress { get; }

    public LogoRequest Logo { get; }

    public long ResumeSeconds { get; }

    public string ResumeText => ResumeSeconds <= 0
        ? TranslationSource.Instance.Get("Movies.StartOver")
        : string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            TranslationSource.Instance.Get("Movies.Resume"),
            TimeSpan.FromSeconds(ResumeSeconds).ToString(@"mm\:ss"));
}

public static class WatchedLabel
{
    public static string For(DateTimeOffset watchedAtUtc)
    {
        var elapsed = DateTimeOffset.UtcNow - watchedAtUtc;
        var t = TranslationSource.Instance;
        if (elapsed < TimeSpan.FromMinutes(1))
        {
            return t.Get("Home.WatchedNow");
        }

        if (elapsed < TimeSpan.FromHours(1))
        {
            return t.Get("Home.WatchedMinutes", Math.Max(1, (int)elapsed.TotalMinutes));
        }

        if (elapsed < TimeSpan.FromDays(1))
        {
            var hours = Math.Max(1, (int)elapsed.TotalHours);
            return hours == 1
                ? t.Get("Home.WatchedHour")
                : t.Get("Home.WatchedHours", hours);
        }

        var days = Math.Max(1, (int)elapsed.TotalDays);
        return days == 1
            ? t.Get("Home.WatchedDay")
            : t.Get("Home.WatchedDays", days);
    }
}
