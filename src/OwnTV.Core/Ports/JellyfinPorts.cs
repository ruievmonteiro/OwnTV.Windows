using OwnTV.Core.Files;

namespace OwnTV.Core.Ports;

/// <summary>
/// The Jellyfin client surface this slice uses (Core <c>JellyfinClient</c>): discovery, password
/// and Quick Connect sign-in, libraries/children browsing with paging, playback info with
/// host-pinned direct targets, and session progress reporting. Authenticated calls never follow
/// redirects; only the anonymous discovery call does.
/// </summary>
public interface IJellyfinClient
{
    /// <summary>Resolves a typed address to the server (version-gated at 10.10+).</summary>
    Task<JellyfinServerInfo> DiscoverServerAsync(string address, CancellationToken ct = default);

    /// <summary>Signs in with username/password under a fresh per-sign-in device id, then reads the libraries.</summary>
    Task<(JellyfinServerInfo Server, JellyfinSession Session, IReadOnlyList<JellyfinItem> Libraries)> ConnectAsync(
        string address, string username, string password, CancellationToken ct = default);

    /// <summary>
    /// Quick Connect: issues a code via <paramref name="onCode"/>, then polls until a human
    /// approves it on the server (5-minute budget, Core semantics).
    /// </summary>
    Task<(JellyfinServerInfo Server, JellyfinSession Session, IReadOnlyList<JellyfinItem> Libraries)> ConnectWithCodeAsync(
        string address, Action<string> onCode, CancellationToken ct = default);

    /// <summary>Ends the session on the server (Core <c>Sessions/Logout</c>).</summary>
    Task SignOutAsync(string serverUrl, JellyfinSession session, CancellationToken ct = default);

    /// <summary>The account's library views (Core <c>UserViews</c>).</summary>
    Task<IReadOnlyList<JellyfinItem>> GetLibrariesAsync(string serverUrl, JellyfinSession session, CancellationToken ct = default);

    /// <summary>
    /// One folder's direct children in server order with user data (Core <c>children</c>);
    /// a null parent means the libraries themselves.
    /// </summary>
    Task<IReadOnlyList<JellyfinItem>> GetChildrenAsync(
        string serverUrl, JellyfinSession session, string? parentId, CancellationToken ct = default);

    /// <summary>Every item of the given types below a parent, all pages (Core <c>items</c>).</summary>
    Task<IReadOnlyList<JellyfinItem>> GetItemsAsync(
        string serverUrl, JellyfinSession session, string parentId, string kind, CancellationToken ct = default);

    /// <summary>A show's seasons (Core <c>seasons</c> endpoint, single page).</summary>
    Task<IReadOnlyList<JellyfinItem>> GetSeasonsAsync(
        string serverUrl, JellyfinSession session, string seriesId, CancellationToken ct = default);

    /// <summary>A show's episodes (Core <c>episodes</c> endpoint, paged).</summary>
    Task<IReadOnlyList<JellyfinItem>> GetEpisodesAsync(
        string serverUrl, JellyfinSession session, string seriesId, CancellationToken ct = default);

    /// <summary>
    /// Playback info for an item (Core <c>playback</c>): direct-stream and/or server-transcode
    /// URLs under this client's device profile, with external subtitle tracks.
    /// </summary>
    Task<JellyfinPlayback> GetPlaybackAsync(
        string serverUrl, JellyfinSession session, string itemId,
        bool audio = false, bool transcode = false, string? mediaSourceId = null, CancellationToken ct = default);

    /// <summary>
    /// Where a direct-play URL really leads (Core <c>directTarget</c>): probes with a 1-byte
    /// Range request; a redirect to another host means "play the target without the header".
    /// Returns the URL to open and whether it is still this server's own (needs the header).
    /// </summary>
    Task<(string Url, bool OwnServer)> ResolveDirectTargetAsync(
        string serverUrl, JellyfinSession session, string url, CancellationToken ct = default);

    /// <summary>The MediaBrowser Authorization value for a session (token included, never logged).</summary>
    string AuthorizationHeader(JellyfinSession session);

    /// <summary>Reports a playback START/PROGRESS/STOP to the server, plus the watched mark on stop.</summary>
    Task ReportPlaybackAsync(
        string serverUrl, JellyfinSession session, string itemId, JellyfinProgressEvent progress, CancellationToken ct = default);

    /// <summary>Reports an offline play's outcome, but only when it is newer than the server's state.</summary>
    Task ReportOfflinePlaybackAsync(
        string serverUrl, JellyfinSession session, string itemId, JellyfinProgressEvent progress, CancellationToken ct = default);

    /// <summary>
    /// Watched or resumable items of the given kinds with user data (Core <c>watchedItems</c>,
    /// the progress pull's fetch): paged, strict like every other listing.
    /// </summary>
    Task<IReadOnlyList<JellyfinItem>> GetWatchedItemsAsync(
        string serverUrl, JellyfinSession session, string kinds, string filter, CancellationToken ct = default);

    /// <summary>One item's server-side user data (resume point, watched, last played).</summary>
    Task<JellyfinUserData?> GetUserDataAsync(
        string serverUrl, JellyfinSession session, string itemId, CancellationToken ct = default);

    /// <summary>Server skip segments for an item; empty when the server has none or fails.</summary>
    Task<IReadOnlyList<JellyfinMediaSegment>> GetSegmentsAsync(
        string serverUrl, JellyfinSession session, string itemId, CancellationToken ct = default);

    /// <summary>A tagged image URL for an item, or null without a tag (Core <c>image</c>).</summary>
    string? GetImageUrl(string serverUrl, string itemId, string kind, string? tag);
}
