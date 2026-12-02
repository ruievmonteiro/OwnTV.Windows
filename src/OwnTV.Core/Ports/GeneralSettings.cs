using System.Globalization;

namespace OwnTV.Core.Ports;

/// <summary>
/// Settings that have no dedicated store yet. Values are kept by catalog key so new rows can be
/// enabled without growing a record with dozens of near-identical properties.
/// </summary>
public sealed class GeneralSettings
{
    private static readonly Dictionary<string, string> Defaults = new(StringComparer.Ordinal)
    {
        ["theme"] = "dark",
        ["accent"] = "teal",
        ["popup_size"] = "100",
        ["ambient_glow"] = "false",
        ["animations"] = "true",
        ["live_opens_in"] = "list",
        ["vod_view"] = "grid",
        ["guide_size"] = "100",
        ["guide_density"] = "100",
        ["highlight_thickness"] = "3",
        ["highlight_color"] = "teal",
        ["glass_background"] = "plain",
        ["glass_picture"] = "",
        ["glass_look"] = "soft",
        ["glass_darken"] = "0",
        ["glass_blur"] = "8",
        ["glass_opacity"] = "85",
        ["font_size"] = "13",
        ["popup_font_size"] = "12",
        ["ui_font"] = "jakarta",
        ["popup_font"] = "jakarta",
        ["metadata_source"] = "provider",
        ["metadata_language"] = "pt-PT",
        ["subtitle_language"] = "pt-PT",
        ["subtitle_normalize"] = "true",
        ["customize_hidden_movie"] = "",
        ["customize_hidden_series"] = "",
        ["home_trending"] = "true",
        ["home_trending_style"] = "banner",
        ["home_hero_preview"] = "true",
        ["home_live_row"] = "true",
        ["home_movies_row"] = "true",
        ["home_series_row"] = "true",
        ["browse_last_category"] = "true",
        ["browse_last_category_value"] = "",
        ["browse_guide_follow"] = "true",
        ["browse_last_item"] = "true",
        ["browse_last_item_value"] = "",
        ["menu_quick_actions"] = "true",
        ["menu_details"] = "true",
        ["profile_lock"] = "false",
        ["autoplay"] = "true",
        ["resume"] = "true",
        ["pause_seek"] = "false",
        ["gestures"] = "true",
        ["seek_step"] = "10",
        ["volume"] = "100",
        ["volume_step"] = "5",
        ["persist_choices"] = "true",
        ["latency_profile"] = "low",
        ["playback_speed"] = "1",
        ["skip_intro"] = "true",
        ["introdb_key"] = "",
        ["external_player_path"] = "",
        ["external_player_formats"] = "",
        ["aspect"] = "fit",
        ["zoom"] = "100",
        ["hdr"] = "false",
        ["fps"] = "0",
        ["brightness"] = "50",
        ["audio_track"] = "auto",
        ["passthrough"] = "false",
        ["volume_boost"] = "false",
        ["subtitle_track"] = "auto",
        ["subtitle_size"] = "100",
        ["subtitle_font"] = "sans-serif",
        ["subtitle_color"] = "",
        ["subtitle_position"] = "100",
        ["subtitle_background"] = "-1",
        ["subtitle_anchor"] = "default",
        ["channel_numbers"] = "true",
        ["channel_logos"] = "true",
        ["live_preview"] = "true",
        ["preview_sound"] = "false",
        ["guide_follow_live"] = "true",
        ["guide_catchup"] = "true",
        ["epg.feed_refresh_hours"] = "6",
        ["proxy.enabled"] = "false",
        ["proxy.host"] = "",
        ["proxy.port"] = "0",
        ["proxy.username"] = "",
        ["proxy.password"] = "",
        ["dns.enabled"] = "false",
        ["dns.host"] = "",
        ["dns.port"] = "53",
        ["dns.doh"] = "",
        ["watch_history"] = "true",
        ["keep_watching"] = "3",
        ["live_category_order"] = "",
        ["wifi_only"] = "false",
        ["download_connections"] = "8",
        ["download_provider_cap"] = "4",
        ["reminder_lead"] = "5",
        ["settings_lock"] = "false",
        ["settings_lock_pin"] = "",
        ["measured_stats"] = "false",
        ["logging"] = "false",
        ["feature.f2"] = "true",
        ["feature.f3"] = "true",
        ["feature.f4a"] = "true",
        ["feature.f5"] = "true",
        ["feature.f6"] = "true",
        ["feature.f7"] = "true",
    };

    private readonly Dictionary<string, string> _overrides;

    public GeneralSettings(IReadOnlyDictionary<string, string>? overrides = null)
    {
        _overrides = overrides is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(overrides, StringComparer.Ordinal);
    }

    /// <summary>Only user-changed values; defaults are applied on read.</summary>
    public IReadOnlyDictionary<string, string> Overrides => _overrides;

    public string Get(string key) =>
        _overrides.TryGetValue(key, out var value) ? value : Defaults.GetValueOrDefault(key, string.Empty);

    public bool GetBool(string key) => bool.TryParse(Get(key), out var value) && value;

    public int GetInt(string key) => int.TryParse(Get(key), CultureInfo.InvariantCulture, out var value) ? value : 0;

    public GeneralSettings With(string key, string value)
    {
        var next = new Dictionary<string, string>(_overrides, StringComparer.Ordinal) { [key] = value };
        return new GeneralSettings(next);
    }

    public GeneralSettings With(string key, bool value) => With(key, value ? "true" : "false");

    public GeneralSettings With(string key, int value) => With(key, value.ToString(CultureInfo.InvariantCulture));
}

public interface IGeneralSettingsStore
{
    Task<GeneralSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(GeneralSettings settings, CancellationToken ct = default);
}
