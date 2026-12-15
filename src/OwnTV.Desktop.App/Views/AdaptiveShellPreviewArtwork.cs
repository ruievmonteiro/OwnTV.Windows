using System.IO;
using System.Windows.Media.Imaging;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Read-only representative artwork for the isolated shell preview. The production loaders
/// (<see cref="VodArtwork"/>, <see cref="HeroImageLoader"/>) are not reused here: on a cache
/// miss they perform network requests and write/prune the disk cache. Wide images come first
/// from the dev-time exported backdrops under docs/ui-reference/artwork/backdrops (see
/// export-backdrops.py; found by walking up from the exe directory), supplemented by the
/// already-cached files under <see cref="AppPaths.ArtworkRoot"/>. Everything is read-only:
/// no writes, no database, no network — titles in the preview stay neutral mock labels.
/// </summary>
internal static class AdaptiveShellPreviewArtwork
{
    private sealed record Candidate(string Path, int PixelWidth, int PixelHeight, long FileLength);

    /// <summary>
    /// Wide (backdrop-like) images: exported local reference backdrops first (filename order
    /// is the exporter's deterministic selection order), then cached landscape images.
    /// </summary>
    public static IReadOnlyList<BitmapImage> LoadWide(int count, int decodeWidth)
    {
        var images = new List<BitmapImage>();
        if (FindExportedBackdropsDir() is { } exportedDir)
        {
            try
            {
                foreach (var path in Directory.EnumerateFiles(exportedDir).OrderBy(p => p, StringComparer.Ordinal))
                {
                    if (TryReadCandidate(path, new FileInfo(path).Length) is { } candidate &&
                        Decode(candidate, decodeWidth) is { } image)
                    {
                        images.Add(image);
                        if (images.Count >= count)
                        {
                            return images;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Unreadable export directory: fall through to the cache supplement below.
            }
        }

        if (images.Count < count)
        {
            images.AddRange(LoadFromCache(count - images.Count, decodeWidth, landscape: true));
        }

        return images;
    }

    /// <summary>Portrait (poster-like) cached images, best quality first, decoded at most <paramref name="decodeWidth"/> px wide.</summary>
    public static IReadOnlyList<BitmapImage> LoadTall(int count, int decodeWidth) =>
        LoadFromCache(count, decodeWidth, landscape: false);

    private static string? FindExportedBackdropsDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && dir is not null; depth++)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "ui-reference", "artwork", "backdrops");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static IReadOnlyList<BitmapImage> LoadFromCache(int count, int decodeWidth, bool landscape)
    {
        var images = new List<BitmapImage>();
        try
        {
            var root = AppPaths.ArtworkRoot;
            if (!Directory.Exists(root))
            {
                return images;
            }

            // Largest files first tend to be the highest-resolution artwork. Headers are
            // read lazily in that order and the scan stops once enough candidates of the
            // requested orientation are found. Backdrops are rare in this cache (the Home
            // hero loads them memory-only), so a wide request may need to scan deep and
            // falls back to the largest other-orientation images rather than placeholders.
            var matching = new List<Candidate>();
            var others = new List<Candidate>();
            foreach (var file in Directory.EnumerateFiles(root, "*.img")
                         .Select(path => (Path: path, Length: new FileInfo(path).Length))
                         .OrderByDescending(file => file.Length)
                         .ThenBy(file => file.Path, StringComparer.Ordinal))
            {
                if (TryReadCandidate(file.Path, file.Length) is not { } candidate)
                {
                    continue;
                }

                var isLandscape = candidate.PixelWidth >= candidate.PixelHeight * 1.25;
                if (isLandscape == landscape)
                {
                    matching.Add(candidate);
                    if (matching.Count >= count)
                    {
                        break;
                    }
                }
                else
                {
                    others.Add(candidate);
                }
            }

            if (matching.Count < count)
            {
                matching.AddRange(others.Take(count - matching.Count));
            }

            foreach (var candidate in matching.Take(count))
            {
                if (Decode(candidate, decodeWidth) is { } image)
                {
                    images.Add(image);
                }
            }
        }
        catch (Exception)
        {
            // Missing or unreadable cache: the preview keeps its gradient placeholders.
        }

        return images;
    }

    private static Candidate? TryReadCandidate(string path, long length)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            var frame = decoder.Frames[0];
            return new Candidate(path, frame.PixelWidth, frame.PixelHeight, length);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static BitmapImage? Decode(Candidate candidate, int decodeWidth)
    {
        try
        {
            using var stream = File.OpenRead(candidate.Path);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            if (candidate.PixelWidth > decodeWidth)
            {
                image.DecodePixelWidth = decodeWidth;
            }

            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
