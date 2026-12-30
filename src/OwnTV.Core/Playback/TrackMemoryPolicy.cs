namespace OwnTV.Core.Playback;

/// <summary>
/// One media track as the ladder/memory policy sees it. Identity for matching is the
/// <i>language</i> (plus codec/title for display) — never the engine's per-load track id,
/// which changes between streams of the same channel (Core <c>TrackOption</c>).
/// </summary>
/// <param name="Id">Engine track id for this load only (mpv <c>track-list</c> id); never persisted.</param>
/// <param name="Lang">Track language tag as reported (any ISO spelling), or null.</param>
/// <param name="Codec">Track codec name, or null.</param>
/// <param name="Title">Track title, or null.</param>
/// <param name="Selected">Whether this track is currently selected by the engine.</param>
/// <param name="IsImage">Bitmap subtitle (PGS/VOBSUB/…): cannot be drawn by every engine path.</param>
public sealed record TrackDescriptor(
    string Id,
    string? Lang = null,
    string? Codec = null,
    string? Title = null,
    bool Selected = false,
    bool IsImage = false);

/// <summary>What to do with subtitles for a remembered choice (Core <c>TrackMemory.SubtitleAction</c>).</summary>
public enum SubtitleTrackActionKind
{
    /// <summary>Leave the current selection alone.</summary>
    None,

    /// <summary>Turn subtitles off (persistent choice <c>"off"</c> and something is showing).</summary>
    Off,

    /// <summary>Select <see cref="SubtitleTrackAction.Track"/>.</summary>
    Select,
}

/// <summary>The subtitle decision: kind plus the track to select when kind is Select.</summary>
public sealed record SubtitleTrackAction(SubtitleTrackActionKind Kind, TrackDescriptor? Track = null)
{
    public static readonly SubtitleTrackAction None = new(SubtitleTrackActionKind.None);
    public static readonly SubtitleTrackAction Off = new(SubtitleTrackActionKind.Off);
    public static SubtitleTrackAction Select(TrackDescriptor track) => new(SubtitleTrackActionKind.Select, track);
}

/// <summary>
/// Remembered audio/subtitle choice turned into what the engine should do once it knows
/// the stream's tracks — ported from Core <c>TrackMemory</c> + <c>subtitleLanguageMatches</c>
/// (<c>SubtitleLanguage.kt</c>). A remembered choice is stored as a <i>language</i>, not a
/// track id. When the stream has no track in that language nothing changes, so the global
/// preferred-language/engine default still applies and the stored preference is kept.
/// </summary>
public static class TrackMemoryPolicy
{
    /// <summary>Stored subtitle choice meaning "the user turned subtitles off here"
    /// (Core <c>PlaybackPrefsStore.SUBTITLES_OFF</c>).</summary>
    public const string SubtitlesOff = "off";

    /// <summary>The audio track to switch to, or null when none matches or a matching one
    /// is already playing. First match in list order wins among same-language duplicates.</summary>
    public static TrackDescriptor? AudioToSelect(IReadOnlyList<TrackDescriptor> tracks, string? lang)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        if (string.IsNullOrWhiteSpace(lang))
        {
            return null;
        }

        if (tracks.Any(t => t.Selected && LanguageMatches(lang, t.Lang)))
        {
            return null;
        }

        return tracks.FirstOrDefault(t => LanguageMatches(lang, t.Lang));
    }

    /// <summary>
    /// What to do with subtitles. <paramref name="allowImage"/> is false where a bitmap
    /// subtitle cannot be drawn (Core mpv live); a remembered choice never forces that path.
    /// </summary>
    public static SubtitleTrackAction SubtitleActionFor(
        IReadOnlyList<TrackDescriptor> tracks, string? choice, bool allowImage)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        if (string.IsNullOrWhiteSpace(choice))
        {
            return SubtitleTrackAction.None;
        }

        if (string.Equals(choice, SubtitlesOff, StringComparison.Ordinal))
        {
            return tracks.Any(t => t.Selected) ? SubtitleTrackAction.Off : SubtitleTrackAction.None;
        }

        if (tracks.Any(t => t.Selected && LanguageMatches(choice, t.Lang)))
        {
            return SubtitleTrackAction.None;
        }

        var track = tracks.FirstOrDefault(t => LanguageMatches(choice, t.Lang) && (allowImage || !t.IsImage));
        return track is not null ? SubtitleTrackAction.Select(track) : SubtitleTrackAction.None;
    }

    /// <summary>Matches ISO-639-1/2 and regional tags (<c>eng</c>, <c>en</c>, <c>en-US</c>).</summary>
    public static bool LanguageMatches(string? preferred, string? actual)
    {
        if (string.IsNullOrWhiteSpace(preferred) || string.IsNullOrWhiteSpace(actual))
        {
            return false;
        }

        return LanguageIdentity(preferred) == LanguageIdentity(actual);
    }

    // ISO 639-2/B (bibliographic) → 639-2/T (terminology). Broadcast/Matroska tracks often
    // carry the B form ("ger", "fre") — Core's map, verbatim.
    private static readonly Dictionary<string, string> BibliographicToTerminology = new(StringComparer.Ordinal)
    {
        ["alb"] = "sqi", ["arm"] = "hye", ["baq"] = "eus", ["bur"] = "mya", ["chi"] = "zho",
        ["cze"] = "ces", ["dut"] = "nld", ["fre"] = "fra", ["geo"] = "kat", ["ger"] = "deu",
        ["gre"] = "ell", ["ice"] = "isl", ["mac"] = "mkd", ["mao"] = "mri", ["may"] = "msa",
        ["per"] = "fas", ["rum"] = "ron", ["slo"] = "slk", ["tib"] = "bod", ["wel"] = "cym",
    };

    // ISO 639-2/T → 639-1 for Core TrackLanguages.CODES (the languages tracks are tagged
    // with), so every spelling of one language shares one identity.
    private static readonly Dictionary<string, string> TerminologyToTwoLetter = new(StringComparer.Ordinal)
    {
        ["ara"] = "ar", ["ben"] = "bn", ["bos"] = "bs", ["bul"] = "bg", ["cat"] = "ca",
        ["ces"] = "cs", ["dan"] = "da", ["deu"] = "de", ["ell"] = "el", ["eng"] = "en",
        ["est"] = "et", ["fas"] = "fa", ["fin"] = "fi", ["fra"] = "fr", ["heb"] = "he",
        ["hin"] = "hi", ["hrv"] = "hr", ["hun"] = "hu", ["ind"] = "id", ["ita"] = "it",
        ["jpn"] = "ja", ["kor"] = "ko", ["kur"] = "ku", ["lav"] = "lv", ["lit"] = "lt",
        ["mal"] = "ml", ["mkd"] = "mk", ["msa"] = "ms", ["nld"] = "nl", ["nor"] = "no",
        ["pan"] = "pa", ["pol"] = "pl", ["por"] = "pt", ["ron"] = "ro", ["rus"] = "ru",
        ["slk"] = "sk", ["slv"] = "sl", ["spa"] = "es", ["sqi"] = "sq", ["srp"] = "sr",
        ["swe"] = "sv", ["tam"] = "ta", ["tel"] = "te", ["tha"] = "th", ["tgl"] = "tl",
        ["tur"] = "tr", ["ukr"] = "uk", ["urd"] = "ur", ["vie"] = "vi", ["zho"] = "zh",
    };

    /// <summary>
    /// Canonical identity of a language tag: primary subtag, bibliographic→terminology,
    /// then to the ISO-639-1 form where one is known (Core's <c>languageIdentity</c> via
    /// <c>Locale.isO3Language</c> → 639-1). Unknown tags keep their primary subtag.
    /// </summary>
    public static string LanguageIdentity(string tag)
    {
        ArgumentNullException.ThrowIfNull(tag);
        var primary = PrimarySubtag(tag);
        if (BibliographicToTerminology.TryGetValue(primary, out var terminology))
        {
            primary = terminology;
        }

        return TerminologyToTwoLetter.TryGetValue(primary, out var twoLetter) ? twoLetter : primary;
    }

    private static string PrimarySubtag(string tag)
    {
        var trimmed = tag.Trim().Replace('_', '-').ToLowerInvariant();
        var dash = trimmed.IndexOf('-');
        return dash >= 0 ? trimmed[..dash] : trimmed;
    }
}
