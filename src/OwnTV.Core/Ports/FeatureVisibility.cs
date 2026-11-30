namespace OwnTV.Core.Ports;

/// <summary>
/// Single mapping from a rollout flag to the settings/shell surfaces it owns. The flags never
/// delete or migrate data: they only hide entry points, so re-enabling a phase restores them.
/// </summary>
public static class FeatureVisibility
{
    private static readonly HashSet<string> F2Leaves = new(StringComparer.Ordinal)
    {
        "playlists", "epg-sources", "stalker", "catchup-sources", "source-filters",
    };

    private static readonly HashSet<string> F2Rows = new(StringComparer.Ordinal)
    {
        "playlists", "epg_sources", "catchup", "advanced_sources",
    };

    private static readonly HashSet<string> F3Leaves = new(StringComparer.Ordinal)
    {
        "latency", "playback", "external-player",
    };

    private static readonly HashSet<string> F3Rows = new(StringComparer.Ordinal)
    {
        "latency", "playback", "external_player",
    };

    private static readonly HashSet<string> F4ALeaves = new(StringComparer.Ordinal)
    {
        "subtitle-appearance", "open-subtitles", "delete-subtitles",
    };

    private static readonly HashSet<string> F4ARows = new(StringComparer.Ordinal)
    {
        "subtitle_appearance", "subtitle_search", "delete_subtitles_row",
        "open_subtitles", "delete_subtitles", "subtitle_language",
    };

    private static readonly HashSet<string> F5Leaves = new(StringComparer.Ordinal)
    {
        "recordings", "schedule", "storage", "keep-watching", "clear-history",
    };

    private static readonly HashSet<string> F5Rows = new(StringComparer.Ordinal)
    {
        "recordings", "schedule", "storage", "reminders", "keep_watching", "clear_history",
        "wifi_only", "download_connections", "download_provider_cap",
        "home_movies_row", "home_series_row",
    };

    private static readonly HashSet<string> F6Leaves = new(StringComparer.Ordinal)
    {
        "profiles", "profile-lock", "parental", "language",
    };

    private static readonly HashSet<string> F6Rows = new(StringComparer.Ordinal)
    {
        "profile_add", "profile_one", "profile_lock", "profile_parental", "language",
    };

    private static readonly HashSet<string> F7Leaves = new(StringComparer.Ordinal)
    {
        "sports", "sports-leagues", "sports-teams", "sports-alerts",
    };

    public static bool Group(string slug, GeneralSettings settings) => slug switch
    {
        "sources" => Enabled(RolloutFeature.F2, settings),
        "player" or "picture" => Enabled(RolloutFeature.F3, settings),
        "watching" => Enabled(RolloutFeature.F5, settings),
        "profile" => Enabled(RolloutFeature.F6, settings),
        _ => true,
    };

    public static bool Leaf(string slug, GeneralSettings settings) =>
        (!F2Leaves.Contains(slug) || Enabled(RolloutFeature.F2, settings)) &&
        (!F3Leaves.Contains(slug) || Enabled(RolloutFeature.F3, settings)) &&
        (!F4ALeaves.Contains(slug) || Enabled(RolloutFeature.F4A, settings)) &&
        (!F5Leaves.Contains(slug) || Enabled(RolloutFeature.F5, settings)) &&
        (!F6Leaves.Contains(slug) || Enabled(RolloutFeature.F6, settings)) &&
        (!F7Leaves.Contains(slug) || Enabled(RolloutFeature.F7, settings));

    public static bool Row(string key, GeneralSettings settings)
    {
        // Rollout switches must remain reachable even when the phase they control is off.
        if (key.StartsWith("feature.", StringComparison.Ordinal))
        {
            return true;
        }

        return
            (!F2Rows.Contains(key) || Enabled(RolloutFeature.F2, settings)) &&
            (!F3Rows.Contains(key) || Enabled(RolloutFeature.F3, settings)) &&
            (!F4ARows.Contains(key) || Enabled(RolloutFeature.F4A, settings)) &&
            (!F5Rows.Contains(key) || Enabled(RolloutFeature.F5, settings)) &&
            (!F6Rows.Contains(key) || Enabled(RolloutFeature.F6, settings)) &&
            (key != "sports" || Enabled(RolloutFeature.F7, settings));
    }

    public static bool Enabled(RolloutFeature feature, GeneralSettings settings) =>
        FeatureFlags.IsEnabled(settings, feature);
}
