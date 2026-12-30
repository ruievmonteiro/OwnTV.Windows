namespace OwnTV.Core.Files;

/// <summary>A Jellyfin server as discovered (Core <c>JellyfinClient.Server</c>).</summary>
public sealed record JellyfinServerInfo(string Name, string Url);

/// <summary>
/// A signed-in Jellyfin session. The token lives in memory only and is redacted from
/// <see cref="ToString"/> by construction (Core seals it in the Android Keystore; Windows has
/// no equivalent vault in this codebase, so nothing here is persisted).
/// </summary>
public sealed class JellyfinSession(string userId, string token, string? deviceId = null)
{
    public string UserId { get; } = userId;
    public string DeviceId { get; } = deviceId ?? string.Empty;

    internal string Token { get; } = token;

    /// <summary>The access token for the client's Authorization header (never logged).</summary>
    public string AccessToken => Token;

    public override string ToString() =>
        $"JellyfinSession {{ UserId = {UserId}, Token = *** }}";
}

/// <summary>What the server says about one item for this user (Core <c>JellyfinUserData</c>).</summary>
public sealed record JellyfinUserData(long PositionMs, bool Played, long? LastPlayedAtMs);

/// <summary>
/// One Jellyfin item (Core <c>JellyfinItem</c>): a library view, movie, series, season, episode
/// or audio item, with the user's resume state when the server sent it.
/// </summary>
public sealed record JellyfinItem(
    string Id,
    string Name,
    string? Type = null,
    string? CollectionType = null,
    string? Overview = null,
    int? Year = null,
    double? Rating = null,
    int? DurationSecs = null,
    long? AddedAtMs = null,
    long? AirDateMs = null,
    int? Index = null,
    int? ParentIndex = null,
    string? SeriesId = null,
    string? PrimaryTag = null,
    string? BackdropTag = null,
    int? TmdbId = null,
    JellyfinUserData? UserData = null,
    string? Artist = null,
    string? Album = null,
    string? AlbumId = null,
    string? AlbumArtTag = null,
    bool IsFolder = false,
    string? MediaType = null)
{
    /// <summary>The catalog identifier for this item (Core <c>jellyfinItemUri</c>).</summary>
    public string ItemUri => JellyfinItemUri.Of(Id);

    /// <summary>Whether this item is playable media rather than a folder (Core <c>mediaType</c>).</summary>
    public bool IsPlayable => MediaType is "Video" or "Audio";
}

/// <summary>Catalog identifiers for Jellyfin items (Core <c>JellyfinEpisodes.kt</c> helpers).</summary>
public static class JellyfinItemUri
{
    public const string Prefix = "jellyfin://item/";

    public static string Of(string itemId) => Prefix + itemId;

    public static bool IsJellyfinItem(string? url) => ItemIdFrom(url) is not null;

    /// <summary>The item id of a <c>jellyfin://item/{id}</c> URI, or null for anything else.</summary>
    public static string? ItemIdFrom(string? url) =>
        url is not null && url.StartsWith(Prefix, StringComparison.Ordinal)
        && url[Prefix.Length..] is { Length: > 0 } id
        && id.All(ch => char.IsLetterOrDigit(ch) || ch == '-')
            ? id
            : null;
}

/// <summary>An external text subtitle track of a playback (Core <c>JellyfinSubtitle</c>).</summary>
public sealed record JellyfinSubtitle(string Url, int Index, string Title, string? Language, string Format);

/// <summary>
/// What the server offers for one playback (Core <c>JellyfinPlayback</c>): a direct-stream URL
/// when the device profile allows it, and/or the server-side transcoding URL. OwnTV never
/// transcodes locally; the transcode URL is the server's own HLS/MP3 output.
/// </summary>
public sealed record JellyfinPlayback(
    string? DirectUrl,
    string? TranscodeUrl,
    string? PlaySessionId,
    string MediaSourceId,
    IReadOnlyList<JellyfinSubtitle> Subtitles);

/// <summary>Kind of a Jellyfin skip segment (Core <c>MediaSegments</c> types).</summary>
public enum JellyfinSegmentKind
{
    Intro,
    Recap,
    Credits,
    Preview,
}

/// <summary>One server-reported skip segment, milliseconds (Core <c>RawSkipSegment</c> twin).</summary>
public sealed record JellyfinMediaSegment(JellyfinSegmentKind Kind, long StartMs, long EndMs);

/// <summary>Playback reporting kinds (Core <c>JellyfinProgressKind</c>).</summary>
public enum JellyfinProgressKind
{
    Start,
    Progress,
    Stop,
}

/// <summary>One playback progress report (Core <c>JellyfinProgressEvent</c>, fields used here).</summary>
public sealed record JellyfinProgressEvent(
    JellyfinProgressKind Kind,
    long PositionMs,
    string? PlaySessionId,
    string? MediaSourceId,
    bool Transcode,
    bool Paused,
    bool Watched,
    long AtMs,
    bool Offline = false)
{
    public static JellyfinProgressEvent Start(long positionMs, string? playSessionId, string? mediaSourceId, bool transcode, long atMs) =>
        new(JellyfinProgressKind.Start, positionMs, playSessionId, mediaSourceId, transcode, Paused: false, Watched: false, atMs);

    public static JellyfinProgressEvent Progress(long positionMs, string? playSessionId, string? mediaSourceId, bool transcode, bool paused, long atMs) =>
        new(JellyfinProgressKind.Progress, positionMs, playSessionId, mediaSourceId, transcode, paused, Watched: false, atMs);

    public static JellyfinProgressEvent Stop(long positionMs, string? playSessionId, string? mediaSourceId, bool transcode, bool watched, long atMs) =>
        new(JellyfinProgressKind.Stop, positionMs, playSessionId, mediaSourceId, transcode, Paused: false, watched, atMs);
}

/// <summary>A Jellyfin HTTP failure carrying the status code (Core <c>JellyfinClient.Failure</c>).</summary>
public sealed class JellyfinFailureException(int status)
    : IOException($"Jellyfin HTTP {status}")
{
    public int Status { get; } = status;
}

/// <summary>The server is older than the supported floor (Core <c>UnsupportedVersion</c>: 10.10+).</summary>
public sealed class JellyfinUnsupportedVersionException()
    : IOException("Jellyfin 10.10 or later is required");

/// <summary>Quick Connect is switched off on the server (Core <c>QuickConnectDisabled</c>).</summary>
public sealed class JellyfinQuickConnectDisabledException() : IOException();

/// <summary>Quick Connect was not approved in time (Core <c>QuickConnectExpired</c>).</summary>
public sealed class JellyfinQuickConnectExpiredException() : IOException();
