using System.Collections.Concurrent;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Image = System.Windows.Controls.Image;

namespace OwnTV.Desktop.App.Views;

/// <summary>Async poster/backdrop loader with a bounded memory cache.</summary>
public static class VodArtwork
{
    private const int MaxCached = 240;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private static readonly ConcurrentDictionary<string, BitmapImage> Cache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> Recency = new();
    private static readonly object Gate = new();

    public static readonly DependencyProperty UrlProperty = DependencyProperty.RegisterAttached(
        "Url",
        typeof(string),
        typeof(VodArtwork),
        new PropertyMetadata(null, OnUrlChanged));

    public static void SetUrl(Image element, string? value) => element.SetValue(UrlProperty, value);

    public static string? GetUrl(Image element) => (string?)element.GetValue(UrlProperty);

    private static async void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image)
        {
            return;
        }

        var url = e.NewValue as string;
        if (string.IsNullOrWhiteSpace(url))
        {
            image.Source = null;
            return;
        }

        if (Cache.TryGetValue(url, out var cached))
        {
            image.Source = cached;
            Touch(url);
            return;
        }

        image.Source = null;
        try
        {
            var bytes = await Http.GetByteArrayAsync(url).ConfigureAwait(true);
            using var stream = new System.IO.MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            Cache[url] = bitmap;
            Touch(url);
            if (string.Equals(GetUrl(image), url, StringComparison.Ordinal))
            {
                image.Source = bitmap;
            }
        }
        catch (Exception)
        {
            // A missing poster simply leaves the gradient placeholder visible.
        }
    }

    private static void Touch(string url)
    {
        lock (Gate)
        {
            Recency.Remove(url);
            Recency.AddLast(url);
            while (Cache.Count > MaxCached && Recency.First is { } oldest)
            {
                Recency.RemoveFirst();
                Cache.TryRemove(oldest.Value, out _);
            }
        }
    }
}
