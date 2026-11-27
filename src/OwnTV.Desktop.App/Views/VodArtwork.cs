using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Image = System.Windows.Controls.Image;

namespace OwnTV.Desktop.App.Views;

/// <summary>Async poster/backdrop loader with a bounded memory cache and a disk cache.</summary>
public static class VodArtwork
{
    private const int MaxCached = 240;
    private const int MaxDiskFiles = 800;
    private static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(10);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private static readonly SemaphoreSlim Downloads = new(6, 6);
    private static readonly ConcurrentDictionary<string, BitmapImage> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task<BitmapImage?>> Pending = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> Failures = new(StringComparer.Ordinal);
    private static readonly ConditionalWeakTable<Image, CancellationTokenSource> Loads = new();
    private static readonly LinkedList<string> Recency = new();
    private static readonly object Gate = new();

    public static readonly DependencyProperty UrlProperty = DependencyProperty.RegisterAttached(
        "Url",
        typeof(string),
        typeof(VodArtwork),
        new PropertyMetadata(null, OnUrlChanged));

    /// <summary>Optional downscale for small posters; 0 keeps the original size (e.g. backdrops).</summary>
    public static readonly DependencyProperty DecodeWidthProperty = DependencyProperty.RegisterAttached(
        "DecodeWidth",
        typeof(int),
        typeof(VodArtwork),
        new PropertyMetadata(0));

    public static void SetUrl(Image element, string? value) => element.SetValue(UrlProperty, value);

    public static string? GetUrl(Image element) => (string?)element.GetValue(UrlProperty);

    public static void SetDecodeWidth(Image element, int value) => element.SetValue(DecodeWidthProperty, value);

    public static int GetDecodeWidth(Image element) => (int)element.GetValue(DecodeWidthProperty);

    private static async void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image)
        {
            return;
        }

        Cancel(image);
        image.Unloaded -= OnImageUnloaded;
        image.Unloaded += OnImageUnloaded;

        var url = e.NewValue as string;
        if (string.IsNullOrWhiteSpace(url))
        {
            image.Source = null;
            return;
        }

        var key = CacheKey(url, Math.Max(0, GetDecodeWidth(image)));
        if (Cache.TryGetValue(key, out var cached))
        {
            image.Source = cached;
            Touch(key);
            return;
        }

        if (IsFailed(key))
        {
            image.Source = null;
            return;
        }

        image.Source = null;
        var cts = new CancellationTokenSource();
        Loads.Remove(image);
        Loads.Add(image, cts);
        await LoadAsync(image, key, url, GetDecodeWidth(image), cts).ConfigureAwait(true);
    }

    private static void OnImageUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image image)
        {
            Cancel(image);
            image.Unloaded -= OnImageUnloaded;
        }
    }

    private static void Cancel(Image image)
    {
        if (!Loads.TryGetValue(image, out var cts))
        {
            return;
        }

        cts.Cancel();
        cts.Dispose();
        Loads.Remove(image);
    }

    private static async Task LoadAsync(Image image, string key, string url, int width, CancellationTokenSource cts)
    {
        try
        {
            var bitmap = await GetAsync(key, url, width, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || bitmap is null)
            {
                return;
            }

            if (Loads.TryGetValue(image, out var current) && ReferenceEquals(current, cts))
            {
                image.Source = bitmap;
            }
        }
        catch (OperationCanceledException)
        {
            // Container recycled or view closed while the poster was in flight.
        }
        finally
        {
            if (Loads.TryGetValue(image, out var current) && ReferenceEquals(current, cts))
            {
                Loads.Remove(image);
                cts.Dispose();
            }
        }
    }

    private static async Task<BitmapImage?> GetAsync(string key, string url, int width, CancellationToken ct)
    {
        var task = Pending.GetOrAdd(key, _ => LoadRemoteAsync(key, url, width));
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (Pending.TryGetValue(key, out var current) && ReferenceEquals(current, task))
            {
                Pending.TryRemove(key, out _);
            }
        }
    }

    private static async Task<BitmapImage?> LoadRemoteAsync(string key, string url, int width)
    {
        if (Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var acquired = false;
        try
        {
            await Downloads.WaitAsync().ConfigureAwait(false);
            acquired = true;
            if (Cache.TryGetValue(key, out cached))
            {
                return cached;
            }

            if (IsFailed(key))
            {
                return null;
            }

            var path = CachePath(key);
            byte[] bytes;
            if (File.Exists(path))
            {
                bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            }
            else
            {
                bytes = await Http.GetByteArrayAsync(url).ConfigureAwait(false);
                Directory.CreateDirectory(AppPaths.ArtworkRoot);
                var temp = path + ".tmp";
                await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
                PruneDiskCache();
            }

            var bitmap = Decode(bytes, width);
            Cache[key] = bitmap;
            Touch(key);
            return bitmap;
        }
        catch (Exception)
        {
            // Missing or malformed artwork simply leaves the gradient placeholder visible.
            Failures[key] = DateTimeOffset.UtcNow;
            if (Failures.Count > 600)
            {
                Failures.Clear();
            }

            return null;
        }
        finally
        {
            if (acquired)
            {
                Downloads.Release();
            }
        }
    }

    private static BitmapImage Decode(byte[] bytes, int width)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        if (width > 0)
        {
            image.DecodePixelWidth = width;
        }

        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static bool IsFailed(string key) =>
        Failures.TryGetValue(key, out var failedAt) && DateTimeOffset.UtcNow - failedAt < FailureTtl;

    private static string CacheKey(string url, int width) =>
        width > 0 ? url + "|" + width.ToString(CultureInfo.InvariantCulture) : url;

    private static string CachePath(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Path.Combine(AppPaths.ArtworkRoot, Convert.ToHexString(hash) + ".img");
    }

    private static void PruneDiskCache()
    {
        try
        {
            var files = Directory.GetFiles(AppPaths.ArtworkRoot, "*.img");
            if (files.Length <= MaxDiskFiles)
            {
                return;
            }

            foreach (var file in files
                         .OrderByDescending(File.GetLastWriteTimeUtc)
                         .Skip(MaxDiskFiles))
            {
                File.Delete(file);
            }
        }
        catch (Exception)
        {
            // Cache pruning is best effort.
        }
    }

    private static void Touch(string key)
    {
        lock (Gate)
        {
            Recency.Remove(key);
            Recency.AddLast(key);
            while (Cache.Count > MaxCached && Recency.First is { } oldest)
            {
                Recency.RemoveFirst();
                Cache.TryRemove(oldest.Value, out _);
            }
        }
    }
}
