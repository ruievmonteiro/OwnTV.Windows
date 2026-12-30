using OwnTV.Application.Ports;
using OwnTV.Application.Vod;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Files;

/// <summary>
/// The SMB Files slice over the 14.3 local-files contracts: navigation and listing through
/// <see cref="ISmbFileSystem"/> (UNC paths; Core's smb reaches the same folders through its
/// relay), playback-session resolution with Core's queue rules, and per-profile resume progress
/// through <see cref="ILocalFileProgressStore"/> keyed by the UNC location. Credentials are
/// passed per call, used only to establish the OS session, and never retained by this service.
/// </summary>
public sealed class SmbFilesService(
    ILocalFileProgressStore progressStore,
    ISmbFileSystem fileSystem,
    ISmbSessionProvider? sessions = null)
{
    private readonly ILocalFileProgressStore _progressStore =
        progressStore ?? throw new ArgumentNullException(nameof(progressStore));
    private readonly ISmbFileSystem _fileSystem =
        fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
    private readonly ISmbSessionProvider _sessions = sessions ?? NullSessionProvider.Instance;

    /// <summary>
    /// One opened share file: everything the shared player needs (file URI for the UNC path —
    /// mpv opens it natively, no relay — title, resume point, browse queue, captured profile).
    /// Holds no credentials.
    /// </summary>
    public sealed record PlaybackSession(
        SmbSource Source,
        LocalFile File,
        long ProfileId,
        ResolvedPlayback Playback,
        string Title,
        long StartSeconds,
        IReadOnlyList<LocalFile> Queue,
        int QueueIndex);

    /// <summary>
    /// Lists one share folder (segments below the source's base folder). Invalid segments are
    /// rejected before any session or network work; an unreachable or missing folder surfaces
    /// its <see cref="IOException"/> to the caller.
    /// </summary>
    public async Task<FileListing> ListAsync(
        SmbSource source,
        IReadOnlyList<string> segments,
        SmbCredentials? credentials = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var uncPath = source.ToUncPath(segments);
        await EnsureSessionAsync(source, credentials, ct).ConfigureAwait(false);
        return await _fileSystem.ListFolderAsync(uncPath, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens <paramref name="selected"/> from a listing of this source: queues visible media with
    /// Core's rules (audio selection queues audio only; video queues audio+video in browse
    /// order), verifies the file still exists on the share and resolves its resume point.
    /// </summary>
    public async Task<PlaybackSession> OpenAsync(
        IReadOnlyList<LocalFile> visible,
        LocalFile selected,
        SmbSource source,
        long profileId,
        SmbCredentials? credentials = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(visible);
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(source);
        if (selected.Kind is not (LocalFileKind.Audio or LocalFileKind.Video))
        {
            throw new ArgumentException("Only audio and video files can be played.", nameof(selected));
        }

        if (!selected.Location.StartsWith(source.RootUncPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The selected file is not under this SMB source.", nameof(selected));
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

        await EnsureSessionAsync(source, credentials, ct).ConfigureAwait(false);
        return await OpenQueueItemAsync(queue, index, source, profileId, ct).ConfigureAwait(false);
    }

    /// <summary>The next queued item after <paramref name="current"/>, or null at the queue end.</summary>
    public async Task<PlaybackSession?> NextAsync(
        PlaybackSession current,
        SmbCredentials? credentials = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        var nextIndex = current.QueueIndex + 1;
        if (nextIndex >= current.Queue.Count)
        {
            return null;
        }

        await EnsureSessionAsync(current.Source, credentials, ct).ConfigureAwait(false);
        return await OpenQueueItemAsync(current.Queue, nextIndex, current.Source, current.ProfileId, ct)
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
        IReadOnlyList<LocalFile> queue, int index, SmbSource source, long profileId, CancellationToken ct)
    {
        var file = queue[index];
        var size = await _fileSystem.GetFileSizeAsync(file.Location, ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException("The SMB file is no longer available.", file.Location);
        var progress = await _progressStore.ObserveAsync(profileId, ct).ConfigureAwait(false);
        var resumeMs = LocalFileResume.ResumePosition(
            progress, file.Location, size, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) ?? 0;
        return new PlaybackSession(
            source,
            file,
            profileId,
            new ResolvedPlayback(new Uri(file.Location).AbsoluteUri, null, null),
            file.Title,
            resumeMs / 1000,
            queue,
            index);
    }

    private Task EnsureSessionAsync(SmbSource source, SmbCredentials? credentials, CancellationToken ct) =>
        // No credentials: the OS sign-in is used as-is and the provider is not consulted at all.
        string.IsNullOrWhiteSpace(credentials?.Username)
            ? Task.CompletedTask
            : _sessions.EnsureSessionAsync(source, credentials, ct);

    private sealed class NullSessionProvider : ISmbSessionProvider
    {
        internal static readonly NullSessionProvider Instance = new();

        public Task EnsureSessionAsync(SmbSource source, SmbCredentials? credentials, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }
}
