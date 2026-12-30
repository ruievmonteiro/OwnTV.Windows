using OwnTV.Application.Ports;
using OwnTV.Application.Vod;
using OwnTV.Core.Files;
using OwnTV.Core.Playback;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Files;

/// <summary>
/// Jellyfin browsing + playback over the shared player contracts (Core <c>JellyfinClient</c>
/// playback/progress semantics): a session opened here carries the playable URL with its auth
/// header only while the URL stays on the configured server (direct-target evaluation mirrors
/// Core's <c>directTarget</c>), the resume point prefers the per-profile local store and falls
/// back to the server's user data, and progress snapshots report START/PROGRESS/STOP to the
/// server while also landing in the local per-profile store. The session/token itself is
/// in-memory only; nothing secret is persisted or logged.
/// </summary>
public sealed class JellyfinLibraryService(IJellyfinClient client, ILocalFileProgressStore progressStore)
{
    private readonly IJellyfinClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly ILocalFileProgressStore _progressStore =
        progressStore ?? throw new ArgumentNullException(nameof(progressStore));

    /// <summary>
    /// One opened Jellyfin item. <see cref="ToString"/> never prints the session or headers
    /// (both carry the token).
    /// </summary>
    public sealed class PlaybackSession(
        JellyfinServerInfo server,
        JellyfinSession session,
        JellyfinItem item,
        long profileId,
        ResolvedPlayback playback,
        string? playSessionId,
        string mediaSourceId,
        bool transcode,
        IReadOnlyList<JellyfinSubtitle> subtitles)
    {
        public JellyfinServerInfo Server { get; } = server;
        public JellyfinSession Session { get; } = session;
        public JellyfinItem Item { get; } = item;
        public long ProfileId { get; } = profileId;
        public ResolvedPlayback Playback { get; } = playback;
        public string? PlaySessionId { get; } = playSessionId;
        public string MediaSourceId { get; } = mediaSourceId;
        public bool Transcode { get; } = transcode;
        public IReadOnlyList<JellyfinSubtitle> Subtitles { get; } = subtitles;
        public string Title => Item.Name;
        public long StartSeconds { get; init; }

        public override string ToString() =>
            $"JellyfinPlaybackSession {{ ItemId = {Item.Id}, Title = {Item.Name}, Transcode = {Transcode} }}";
    }

    /// <summary>Signs in (password or Quick Connect is the caller's choice) and reads the libraries.</summary>
    public Task<(JellyfinServerInfo Server, JellyfinSession Session, IReadOnlyList<JellyfinItem> Libraries)> ConnectAsync(
        string address, string username, string password, CancellationToken ct = default) =>
        _client.ConnectAsync(address, username, password, ct);

    public Task<(JellyfinServerInfo Server, JellyfinSession Session, IReadOnlyList<JellyfinItem> Libraries)> ConnectWithCodeAsync(
        string address, Action<string> onCode, CancellationToken ct = default) =>
        _client.ConnectWithCodeAsync(address, onCode, ct);

    public Task<IReadOnlyList<JellyfinItem>> GetLibrariesAsync(
        JellyfinServerInfo server, JellyfinSession session, CancellationToken ct = default) =>
        _client.GetLibrariesAsync(server.Url, session, ct);

    public Task<IReadOnlyList<JellyfinItem>> GetChildrenAsync(
        JellyfinServerInfo server, JellyfinSession session, string? parentId, CancellationToken ct = default) =>
        _client.GetChildrenAsync(server.Url, session, parentId, ct);

    /// <summary>
    /// One show's seasons and episodes (Core <c>JellyfinEpisodes.refresh</c> read path): the
    /// show's own endpoints first, then its children by parent — matched on the explicit series
    /// id. The whole-library cache fallback needs the Room catalog and is not part of this slice.
    /// </summary>
    public async Task<(IReadOnlyList<JellyfinItem> Seasons, IReadOnlyList<JellyfinItem> Episodes)> GetShowAsync(
        JellyfinServerInfo server, JellyfinSession session, string seriesId, CancellationToken ct = default)
    {
        var seasons = await _client.GetSeasonsAsync(server.Url, session, seriesId, ct).ConfigureAwait(false);
        var episodes = await _client.GetEpisodesAsync(server.Url, session, seriesId, ct).ConfigureAwait(false);
        if (seasons.Count == 0 || episodes.Count == 0)
        {
            var children = (await _client.GetItemsAsync(server.Url, session, seriesId, "Season,Episode", ct)
                    .ConfigureAwait(false))
                .Where(item => string.Equals(item.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (seasons.Count == 0)
            {
                seasons = children.Where(item => item.Type == "Season").ToList();
            }

            if (episodes.Count == 0)
            {
                episodes = children.Where(item => item.Type == "Episode").ToList();
            }
        }

        return (seasons, episodes);
    }

    /// <summary>
    /// Opens one item for the player: resolves PlaybackInfo, evaluates the direct target's host,
    /// attaches the auth header only on the configured server, picks the resume point (local
    /// per-profile store first, then the server's user data) and reports playback START.
    /// </summary>
    public async Task<PlaybackSession> OpenAsync(
        JellyfinServerInfo server, JellyfinSession session, JellyfinItem item, long profileId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(item);
        var audio = item.MediaType == "Audio";
        var playback = await _client.GetPlaybackAsync(server.Url, session, item.Id, audio, ct: ct).ConfigureAwait(false);
        var resolved = await ResolvePlaybackUrlAsync(server, session, playback, ct).ConfigureAwait(false);

        var local = await _progressStore.ObserveAsync(profileId, ct).ConfigureAwait(false);
        var resumeMs = local.TryGetValue(item.ItemUri, out var localProgress)
            ? localProgress.PositionMs
            : item.UserData?.PositionMs ?? 0;

        var opened = new PlaybackSession(
            server, session, item, profileId, resolved.Playback,
            playback.PlaySessionId, playback.MediaSourceId, resolved.Transcode, playback.Subtitles)
        {
            StartSeconds = resumeMs / 1000,
        };
        await ReportQuietlyAsync(server, session, item.Id, JellyfinProgressEvent.Start(
            resumeMs, playback.PlaySessionId, playback.MediaSourceId, resolved.Transcode, NowMs()), ct)
            .ConfigureAwait(false);
        return opened;
    }

    /// <summary>Re-resolves the playable URL+header for a session (the player's Refresh seam).</summary>
    public async Task<ResolvedPlayback> RefreshPlaybackAsync(PlaybackSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var playback = await _client.GetPlaybackAsync(
            session.Server.Url, session.Session, session.Item.Id,
            audio: session.Item.MediaType == "Audio", transcode: session.Transcode,
            mediaSourceId: session.MediaSourceId, ct: ct).ConfigureAwait(false);
        return (await ResolvePlaybackUrlAsync(session.Server, session.Session, playback, ct).ConfigureAwait(false)).Playback;
    }

    /// <summary>
    /// Persists one player progress sample locally (per profile, keyed by the item URI) and
    /// reports it to the server: PROGRESS while playing, STOP with the watched mark at the end.
    /// Remote reporting failures are swallowed (Core queues them; that retry persistence has no
    /// safe store in this slice — see the stage report), cancellation is not.
    /// </summary>
    public async Task SaveProgressAsync(PlaybackSession session, VodPlaybackSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.DurationMs <= 0)
        {
            return;
        }

        var positionMs = Math.Clamp(snapshot.PositionMs, 0, snapshot.DurationMs);
        await _progressStore.SaveAsync(new LocalFileProgress(
            session.ProfileId,
            session.Item.ItemUri,
            SizeBytes: 0,
            positionMs,
            snapshot.DurationMs,
            NowMs()), ct).ConfigureAwait(false);

        var progress = snapshot.EndReached
            ? JellyfinProgressEvent.Stop(positionMs, session.PlaySessionId, session.MediaSourceId, session.Transcode, watched: true, NowMs())
            : JellyfinProgressEvent.Progress(positionMs, session.PlaySessionId, session.MediaSourceId, session.Transcode, paused: false, NowMs());
        await ReportQuietlyAsync(session.Server, session.Session, session.Item.Id, progress, ct)
            .ConfigureAwait(false);
    }

    /// <summary>The observed local resume map for one profile, keyed by item URI.</summary>
    public Task<IReadOnlyDictionary<string, LocalFileProgress>> ObserveProgressAsync(
        long profileId, CancellationToken ct = default) =>
        _progressStore.ObserveAsync(profileId, ct);

    /// <summary>Server skip segments mapped onto the player's segment contract; empty on any failure.</summary>
    public async Task<IReadOnlyList<SkipSegment>> GetSkipSegmentsAsync(
        JellyfinServerInfo server, JellyfinSession session, string itemId, CancellationToken ct = default)
    {
        var segments = await _client.GetSegmentsAsync(server.Url, session, itemId, ct).ConfigureAwait(false);
        return segments.Select(segment => new SkipSegment(
            segment.Kind switch
            {
                JellyfinSegmentKind.Intro => SkipKind.Intro,
                JellyfinSegmentKind.Recap => SkipKind.Recap,
                JellyfinSegmentKind.Credits => SkipKind.Credits,
                _ => SkipKind.Preview,
            },
            segment.StartMs,
            segment.EndMs)).ToList();
    }

    private async Task<(ResolvedPlayback Playback, bool Transcode)> ResolvePlaybackUrlAsync(
        JellyfinServerInfo server, JellyfinSession session, JellyfinPlayback playback, CancellationToken ct)
    {
        var authorization = _client.AuthorizationHeader(session);
        var headers = StreamHeaders.Encode(new Dictionary<string, string> { ["Authorization"] = authorization });
        if (playback.DirectUrl is { } direct)
        {
            var (url, ownServer) = await _client.ResolveDirectTargetAsync(server.Url, session, direct, ct)
                .ConfigureAwait(false);
            return ownServer
                ? (new ResolvedPlayback(url, null, null, headers), false)
                : (new ResolvedPlayback(url, null, null), false);
        }

        // Server-side transcode profile only; its URL is host-pinned by the client parser.
        var transcodeUrl = playback.TranscodeUrl!;
        var ownHost = Uri.TryCreate(transcodeUrl, UriKind.Absolute, out var uri)
            && string.Equals(uri.Host, new Uri(server.Url).Host, StringComparison.OrdinalIgnoreCase);
        return (new ResolvedPlayback(transcodeUrl, null, null, ownHost ? headers : null), true);
    }

    private async Task ReportQuietlyAsync(
        JellyfinServerInfo server, JellyfinSession session, string itemId, JellyfinProgressEvent progress, CancellationToken ct)
    {
        try
        {
            await _client.ReportPlaybackAsync(server.Url, session, itemId, progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or JellyfinFailureException)
        {
            // Core queues the report for a later retry; without a safe persisted queue the
            // failure is dropped here (local progress above already landed).
        }
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
