using OwnTV.Application.Ports;
using OwnTV.Application.Vod;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Files;

/// <summary>
/// The device-files slice: folder listing, playback-session resolution through the shared
/// player contracts, per-profile resume progress and deletion (Core 1.0.73
/// <c>LocalFiles</c>/<c>LocalFilesService</c>-equivalent + <c>playLocalFiles</c> queue rules).
/// Progress persistence goes through <see cref="ILocalFileProgressStore"/>; the profile is
/// captured in the session at open time, so a profile switch during playback cannot redirect
/// progress writes (14.2 seam).
/// </summary>
public sealed class LocalFilesService(ILocalFileProgressStore progressStore)
{
    private readonly ILocalFileProgressStore _progressStore =
        progressStore ?? throw new ArgumentNullException(nameof(progressStore));

    /// <summary>
    /// One opened file: everything the shared player needs (file URI, title, resume point in the
    /// player's whole-second contract, the browse queue it belongs to and the captured profile).
    /// Same-shape subtitle sidecars are loaded by mpv's own fuzzy external-subtitle matching.
    /// </summary>
    public sealed record PlaybackSession(
        LocalFile File,
        long ProfileId,
        ResolvedPlayback Playback,
        string Title,
        long StartSeconds,
        IReadOnlyList<LocalFile> Queue,
        int QueueIndex);

    /// <summary>
    /// Lists one folder's recognised media entries (Core <c>LocalFiles.list(File)</c>).
    /// A missing folder throws <see cref="DirectoryNotFoundException"/>; unreadable entries
    /// surface their <see cref="UnauthorizedAccessException"/> instead of being silently dropped.
    /// </summary>
    public Task<FileListing> ListAsync(string folderPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        if (!Path.IsPathFullyQualified(folderPath))
        {
            throw new ArgumentException("Folder path must be fully qualified.", nameof(folderPath));
        }

        return Task.Run(() =>
        {
            var entries = new List<LocalFile>();
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(folderPath))
            {
                ct.ThrowIfCancellationRequested();
                var isDirectory = Directory.Exists(entryPath);
                if (!isDirectory && !File.Exists(entryPath))
                {
                    continue;
                }

                var name = Path.GetFileName(entryPath);
                var kind = FileListing.Classify(name, isDirectory);
                if (kind is null)
                {
                    continue;
                }

                long? sizeBytes = isDirectory ? null : new FileInfo(entryPath).Length;
                var modifiedMs = new DateTimeOffset(isDirectory
                        ? Directory.GetLastWriteTimeUtc(entryPath)
                        : File.GetLastWriteTimeUtc(entryPath))
                    .ToUnixTimeMilliseconds();
                entries.Add(new LocalFile(
                    entryPath,
                    name,
                    kind.Value,
                    sizeBytes,
                    modifiedMs > 0 ? modifiedMs : null));
            }

            return new FileListing(entries);
        }, ct);
    }

    /// <summary>
    /// Opens <paramref name="selected"/> from the browse-ordered <paramref name="visible"/> list:
    /// queues the visible media exactly like Core's <c>playLocalFiles</c> (an audio selection
    /// queues audio only; a video selection queues audio and video in browse order), resolves the
    /// file URI for the player and computes the resume point for the captured profile.
    /// </summary>
    public async Task<PlaybackSession> OpenAsync(
        IReadOnlyList<LocalFile> visible,
        LocalFile selected,
        long profileId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(visible);
        ArgumentNullException.ThrowIfNull(selected);
        if (selected.Kind is not (LocalFileKind.Audio or LocalFileKind.Video))
        {
            throw new ArgumentException("Only audio and video files can be played.", nameof(selected));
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

        return await OpenQueueItemAsync(queue, index, profileId, ct).ConfigureAwait(false);
    }

    /// <summary>The next queued item after <paramref name="current"/>, or null at the queue end.</summary>
    public async Task<PlaybackSession?> NextAsync(PlaybackSession current, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        var nextIndex = current.QueueIndex + 1;
        return nextIndex >= current.Queue.Count
            ? null
            : await OpenQueueItemAsync(current.Queue, nextIndex, current.ProfileId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Persists one player progress sample for the session's captured profile. Near-start and
    /// near-end samples delete the row instead (store rules, Core <c>saveLocalPosition</c>).
    /// </summary>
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

    /// <summary>
    /// Deletes a media file only when it still has the size the listing saw (Core
    /// <c>LocalFiles.delete</c> stale-listing guard); on success the captured profile's progress
    /// row goes with it. Folders, subtitles and vanished files are refused.
    /// </summary>
    public async Task<bool> DeleteAsync(LocalFile file, long? profileId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.Kind is not (LocalFileKind.Audio or LocalFileKind.Video))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(file.Location);
            if (!info.Exists || file.SizeBytes is null || info.Length != file.SizeBytes.Value)
            {
                return false;
            }

            info.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        if (profileId is { } id)
        {
            await _progressStore.DeletedAsync(id, file.Location, ct).ConfigureAwait(false);
        }

        return true;
    }

    private async Task<PlaybackSession> OpenQueueItemAsync(
        IReadOnlyList<LocalFile> queue, int index, long profileId, CancellationToken ct)
    {
        var file = queue[index];
        var info = new FileInfo(file.Location);
        if (!info.Exists)
        {
            throw new FileNotFoundException("The local file is no longer available.", file.Location);
        }

        var progress = await _progressStore.ObserveAsync(profileId, ct).ConfigureAwait(false);
        var resumeMs = LocalFileResume.ResumePosition(progress, file.Location, info.Length, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) ?? 0;
        return new PlaybackSession(
            file,
            profileId,
            new ResolvedPlayback(new Uri(file.Location).AbsoluteUri, null, null),
            file.Title,
            resumeMs / 1000,
            queue,
            index);
    }
}
