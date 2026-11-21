using OwnTV.Core.Domain;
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
    int Index);

/// <summary>One 16:9 tile in the Home carousel.</summary>
public sealed record RecentChannel(
    Channel Channel,
    string Name,
    string Category,
    string WatchedText,
    LogoRequest Logo);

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
            return t.Get("Home.WatchedHours", Math.Max(1, (int)elapsed.TotalHours));
        }

        return t.Get("Home.WatchedDays", Math.Max(1, (int)elapsed.TotalDays));
    }
}
