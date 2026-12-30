using OwnTV.Application.Ports;
using OwnTV.Application.Vod;
using OwnTV.Core.Files;
using OwnTV.Core.Playback;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Files;

/// <summary>
/// The WebDAV Files slice over the 14.3/14.4A contracts: PROPFIND listing through
/// <see cref="IWebDavFileSystem"/>, playback-session resolution carrying the Basic sign-in to
/// the player as a header (only ever for the configured host, by construction), and per-profile
/// resume progress through <see cref="ILocalFileProgressStore"/> keyed by the file URL.
/// Credentials are passed per call and never retained by this service.
/// </summary>
public sealed class WebDavFilesService(ILocalFileProgressStore progressStore, IWebDavFileSystem fileSystem)
{
    private readonly ILocalFileProgressStore _progressStore =
        progressStore ?? throw new ArgumentNullException(nameof(progressStore));
    private readonly IWebDavFileSystem _fileSystem =
        fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));

    /// <summary>
    /// One opened server file: the player-ready URL (with the Authorization header for the
    /// configured host when credentials were supplied), title, resume point, browse queue and
    /// captured profile. Holds no credentials.
    /// </summary>
    public sealed record PlaybackSession(
        WebDavSource Source,
        LocalFile File,
        long ProfileId,
        ResolvedPlayback Playback,
        string Title,
        long StartSeconds,
        IReadOnlyList<LocalFile> Queue,
        int QueueIndex);

    /// <summary>
    /// Lists one server folder (segments below the base URL). Invalid segments are rejected
    /// before any HTTP work; server and transport failures surface as
    /// <see cref="WebDavException"/>/<see cref="TimeoutException"/>.
    /// </summary>
    public Task<FileListing> ListAsync(
        WebDavSource source,
        IReadOnlyList<string> segments,
        WebDavCredentials? credentials = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        _ = source.ToFolderUrl(segments); // validate before any HTTP work
        return _fileSystem.ListFolderAsync(source, segments, credentials, ct);
    }

    /// <summary>
    /// Opens <paramref name="selected"/> from a listing of this source: Core's queue rules
    /// (audio selection queues audio only; video queues audio+video in browse order), the file
    /// must still exist on the server, and the Basic header is attached only when the playback
    /// URL is on the configured host.
    /// </summary>
    public async Task<PlaybackSession> OpenAsync(
        IReadOnlyList<LocalFile> visible,
        LocalFile selected,
        WebDavSource source,
        long profileId,
        WebDavCredentials? credentials = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(visible);
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(source);
        if (selected.Kind is not (LocalFileKind.Audio or LocalFileKind.Video))
        {
            throw new ArgumentException("Only audio and video files can be played.", nameof(selected));
        }

        if (!Uri.TryCreate(selected.Location, UriKind.Absolute, out var selectedUri)
            || !string.Equals(selectedUri.Host, source.Host, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The selected file is not on the configured WebDAV host.", nameof(selected));
        }

        var queue = visible
            .Where(file => file.Kind == LocalFileKind.Audio
                || (selected.Kind != LocalFileKind.Audio && file.Kind == LocalFileKind.Video))
            .ToList();
        var index = queue.FindIndex(file => string.Equals(file.Location, selected.Location, StringComparison.Ordinal));
        if (index < 0)
        {
            throw new ArgumentException("The selected file is not in the visible queue.", nameof(selected));
        }

        return await OpenQueueItemAsync(queue, index, source, profileId, credentials, ct).ConfigureAwait(false);
    }

    /// <summary>The next queued item after <paramref name="current"/>, or null at the queue end.</summary>
    public async Task<PlaybackSession?> NextAsync(
        PlaybackSession current,
        WebDavCredentials? credentials = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        var nextIndex = current.QueueIndex + 1;
        return nextIndex >= current.Queue.Count
            ? null
            : await OpenQueueItemAsync(current.Queue, nextIndex, current.Source, current.ProfileId, credentials, ct)
                .ConfigureAwait(false);
    }

    /// <summary>Persists one player progress sample for the session's captured profile.</summary>
    public async Task SaveProgressAsync(PlaybackSession session, VodPlaybackSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.DurationMs <= 0 || session.File.SizeBytes is not { } sizeBytes)
        {
            return;
        }

        var positionMs = Math.Clamp(snapshot.PositionMs, 0, snapshot.DurationMs);
        await _progressStore.SaveAsync(new LocalFileProgress(
            session.ProfileId,
            session.File.Location,
            sizeBytes,
            positionMs,
            snapshot.DurationMs,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ct).ConfigureAwait(false);
    }

    /// <summary>The observed resume map for one profile (badges/Resume affordances in the UI).</summary>
    public Task<IReadOnlyDictionary<string, LocalFileProgress>> ObserveProgressAsync(
        long profileId, CancellationToken ct = default) =>
        _progressStore.ObserveAsync(profileId, ct);

    private async Task<PlaybackSession> OpenQueueItemAsync(
        IReadOnlyList<LocalFile> queue, int index, WebDavSource source, long profileId,
        WebDavCredentials? credentials, CancellationToken ct)
    {
        var file = queue[index];
        var size = await _fileSystem.GetFileSizeAsync(source, file.Location, credentials, ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException("The WebDAV file is no longer available.", file.Location);
        var progress = await _progressStore.ObserveAsync(profileId, ct).ConfigureAwait(false);
        var resumeMs = LocalFileResume.ResumePosition(
            progress, file.Location, size, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) ?? 0;

        // Host-pinned auth: the header is attached only because this URL is on the configured
        // host (enforced above and again by the filesystem layer). Never persisted or logged.
        var headers = WebDavAuth.HeaderValue(credentials) is { } authorization
            ? StreamHeaders.Encode(new Dictionary<string, string> { ["Authorization"] = authorization })
            : null;
        return new PlaybackSession(
            source,
            file,
            profileId,
            new ResolvedPlayback(file.Location, null, null, headers),
            file.Title,
            resumeMs / 1000,
            queue,
            index);
    }
}
