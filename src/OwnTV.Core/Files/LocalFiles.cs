using System.Globalization;

namespace OwnTV.Core.Files;

/// <summary>Kind of a local-file entry. Ported from Core 1.0.73 <c>LocalFileKind</c>.</summary>
public enum LocalFileKind
{
    Folder,
    Video,
    Audio,
    Subtitle,
    AudioSidecar,
}

/// <summary>Browse ordering for a folder listing (Core <c>FileSort</c>).</summary>
public enum FileSort
{
    Name,
    Date,
    Size,
    Type,
}

/// <summary>
/// One device file. <see cref="Location"/> is the full filesystem path (Core also carries
/// Jellyfin/WebDAV/document locations; those are Android-side and not modelled here).
/// </summary>
public sealed record LocalFile(
    string Location,
    string Name,
    LocalFileKind Kind,
    long? SizeBytes = null,
    long? ModifiedAtMs = null)
{
    /// <summary>File name without its extension.</summary>
    public string Title => Name.Contains('.') ? Name[..Name.LastIndexOf('.')] : Name;

    /// <summary>Lower-case extension without the dot, or empty when there is none.</summary>
    public string Extension =>
        Name.Contains('.') ? Name[(Name.LastIndexOf('.') + 1)..].ToLowerInvariant() : string.Empty;
}

/// <summary>
/// One folder's entries with Core's browse rules: subtitles and audio sidecars are not rows,
/// folders always lead, and descending reverses only the ordering inside each group
/// (Core <c>FileListing.visible</c>).
/// </summary>
public sealed class FileListing(IReadOnlyList<LocalFile> entries)
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.Ordinal)
    {
        "3gp", "avi", "flv", "m2ts", "m4v", "mkv", "mov", "mp4", "mpeg", "mpg", "mts", "ogv", "ts", "vob", "webm", "wmv",
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.Ordinal)
    {
        "aac", "ac3", "aiff", "alac", "amr", "ape", "dts", "eac3", "flac", "m4a", "mka", "mp2", "mp3", "oga", "ogg", "opus", "wav", "wma", "wv",
    };

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.Ordinal)
    {
        "srt", "ass", "ssa", "sub", "vtt",
    };

    public IReadOnlyList<LocalFile> Entries { get; } = entries ?? throw new ArgumentNullException(nameof(entries));

    /// <summary>
    /// Classifies one directory entry by name (Core <c>LocalFiles.classify</c>): hidden (leading
    /// dot) and blank names are not files at all, and unrecognised extensions are ignored.
    /// </summary>
    public static LocalFileKind? Classify(string name, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.'))
        {
            return null;
        }

        if (isDirectory)
        {
            return LocalFileKind.Folder;
        }

        var extension = name.Contains('.')
            ? name[(name.LastIndexOf('.') + 1)..].ToLowerInvariant()
            : string.Empty;
        if (VideoExtensions.Contains(extension))
        {
            return LocalFileKind.Video;
        }

        if (AudioExtensions.Contains(extension))
        {
            return LocalFileKind.Audio;
        }

        if (SubtitleExtensions.Contains(extension))
        {
            return LocalFileKind.Subtitle;
        }

        return extension switch
        {
            "lrc" => LocalFileKind.AudioSidecar,
            "jpg" when name.Equals("cover.jpg", StringComparison.OrdinalIgnoreCase)
                || name.Equals("folder.jpg", StringComparison.OrdinalIgnoreCase) => LocalFileKind.AudioSidecar,
            _ => null,
        };
    }

    public IReadOnlyList<LocalFile> Visible(FileSort sort, bool descending)
    {
        var byName = Comparer<LocalFile>.Create(CompareByName);
        IComparer<LocalFile> order = sort switch
        {
            FileSort.Date => Comparer<LocalFile>.Create((a, b) =>
            {
                var byDate = Nullable.Compare(a.ModifiedAtMs, b.ModifiedAtMs);
                return byDate != 0 ? byDate : CompareByName(a, b);
            }),
            FileSort.Size => Comparer<LocalFile>.Create((a, b) =>
            {
                var bySize = Nullable.Compare(a.SizeBytes, b.SizeBytes);
                return bySize != 0 ? bySize : CompareByName(a, b);
            }),
            FileSort.Type => Comparer<LocalFile>.Create((a, b) =>
            {
                var byExtension = string.Compare(a.Extension, b.Extension, StringComparison.Ordinal);
                return byExtension != 0 ? byExtension : CompareByName(a, b);
            }),
            _ => byName,
        };
        if (descending)
        {
            var inner = order;
            order = Comparer<LocalFile>.Create((a, b) => inner.Compare(b, a));
        }

        return Entries
            .Where(entry => entry.Kind is not (LocalFileKind.Subtitle or LocalFileKind.AudioSidecar))
            .OrderBy(entry => entry.Kind != LocalFileKind.Folder)
            .ThenBy(entry => entry, order)
            .ToList();
    }

    public int ItemCount() =>
        Entries.Count(entry => entry.Kind is not (LocalFileKind.Subtitle or LocalFileKind.AudioSidecar));

    /// <summary>The same-basename lyrics sidecar of an audio file, if the folder has one.</summary>
    public LocalFile? AudioLyricsFor(LocalFile media) =>
        Entries.FirstOrDefault(entry => entry.Kind == LocalFileKind.AudioSidecar
            && entry.Extension == "lrc"
            && string.Equals(entry.Title, media.Title, StringComparison.OrdinalIgnoreCase));

    /// <summary>The folder's cover art sidecar (<c>cover.jpg</c> before <c>folder.jpg</c>).</summary>
    public LocalFile? AudioCover() =>
        Entries.FirstOrDefault(entry => entry.Kind == LocalFileKind.AudioSidecar
                && entry.Name.Equals("cover.jpg", StringComparison.OrdinalIgnoreCase))
        ?? Entries.FirstOrDefault(entry => entry.Kind == LocalFileKind.AudioSidecar
            && entry.Name.Equals("folder.jpg", StringComparison.OrdinalIgnoreCase));

    /// <summary>Same-basename subtitle files of a video, by name (Core <c>subtitlesFor</c>).</summary>
    public IReadOnlyList<LocalFile> SubtitlesFor(LocalFile media) =>
        media.Kind != LocalFileKind.Video
            ? []
            : Entries
                .Where(entry => entry.Kind == LocalFileKind.Subtitle
                    && string.Equals(entry.Title, media.Title, StringComparison.OrdinalIgnoreCase))
                .OrderBy(entry => entry.Name, StringComparer.Ordinal)
                .ToList();

    private static int CompareByName(LocalFile a, LocalFile b)
    {
        // Core compares with a PRIMARY-strength collator (case/accent-insensitive), then the raw
        // name, then the location so equal-looking names still order deterministically.
        var byName = string.Compare(a.Name, b.Name, ignoreCase: true, CultureInfo.InvariantCulture);
        if (byName != 0)
        {
            return byName;
        }

        var ordinal = string.CompareOrdinal(a.Name, b.Name);
        return ordinal != 0 ? ordinal : string.CompareOrdinal(a.Location, b.Location);
    }
}

/// <summary>
/// Resume position of a local file, per profile and file path (Core <c>local_file_progress</c>,
/// Room v58). <see cref="UpdatedAt"/> is epoch milliseconds.
/// </summary>
public sealed record LocalFileProgress(
    long ProfileId,
    string Path,
    long SizeBytes,
    long PositionMs,
    long DurationMs,
    long UpdatedAt);

/// <summary>Core <c>LocalFileProgressStore.resumePosition</c> rules, as pure logic.</summary>
public static class LocalFileResume
{
    /// <summary>Retention window: 90 days in milliseconds (Core <c>TimeUnit.DAYS.toMillis(90)</c>).</summary>
    public const long RetentionMs = 90L * 24 * 60 * 60 * 1000;

    /// <summary>
    /// The resume position of a file in an observed map: the entry must match the file's current
    /// size and be inside the retention window.
    /// </summary>
    public static long? ResumePosition(
        IReadOnlyDictionary<string, LocalFileProgress> progress, string path, long sizeBytes, long nowMs)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        return progress.TryGetValue(path, out var entry)
            && entry.SizeBytes == sizeBytes
            && entry.UpdatedAt > nowMs - RetentionMs
            ? entry.PositionMs
            : null;
    }
}
