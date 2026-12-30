namespace OwnTV.Core.Ports;

/// <summary>The track languages one profile last picked for one item (Core
/// <c>PlaybackPrefsStore.tracksFor</c>): either may be null; subtitle may be the
/// "subtitles off" sentinel (<c>OwnTV.Core.Playback.TrackMemoryPolicy.SubtitlesOff</c>).</summary>
public sealed record TrackLanguagePrefs(string? AudioLang, string? SubtitleLang);

/// <summary>
/// Per-item + per-profile audio/subtitle language memory (Core <c>playback_prefs</c> v44:
/// <c>audioLang</c>/<c>subtitleLang</c> columns on the existing Room v58 table — no schema
/// change). Values are <i>languages</i>, never engine track ids. Writes are per-column:
/// remembering audio never touches the subtitle choice, zoom or volume (DAO contract).
/// </summary>
public interface IPlaybackTrackPrefsStore
{
    /// <summary>The remembered languages for (<paramref name="profileId"/>, <paramref name="contentKey"/>),
    /// or nulls when this profile has none for the item.</summary>
    Task<TrackLanguagePrefs> GetTracksAsync(long profileId, string contentKey, CancellationToken ct = default);

    /// <summary>Remember a deliberate audio pick by its language.</summary>
    Task SetAudioLangAsync(long profileId, string contentKey, string audioLang, CancellationToken ct = default);

    /// <summary>Remember a deliberate subtitle pick by its language, or the off sentinel.</summary>
    Task SetSubtitleLangAsync(long profileId, string contentKey, string subtitleLang, CancellationToken ct = default);
}
