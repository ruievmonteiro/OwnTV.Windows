using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Localization;
using BitmapCacheOption = System.Windows.Media.Imaging.BitmapCacheOption;
using BitmapImage = System.Windows.Media.Imaging.BitmapImage;
using Brush = System.Windows.Media.Brush;
using BrushConverter = System.Windows.Media.BrushConverter;
using Brushes = System.Windows.Media.Brushes;
using CancellationToken = System.Threading.CancellationToken;
using CancellationTokenSource = System.Threading.CancellationTokenSource;
using DependencyObject = System.Windows.DependencyObject;
using DependencyProperty = System.Windows.DependencyProperty;
using DependencyPropertyChangedEventArgs = System.Windows.DependencyPropertyChangedEventArgs;
using Ellipse = System.Windows.Shapes.Ellipse;
using FontWeights = System.Windows.FontWeights;
using Grid = System.Windows.Controls.Grid;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using ImageSource = System.Windows.Media.ImageSource;
using Path = System.IO.Path;
using PixelFormats = System.Windows.Media.PixelFormats;
using PropertyMetadata = System.Windows.PropertyMetadata;
using Rect = System.Windows.Rect;
using RenderTargetBitmap = System.Windows.Media.Imaging.RenderTargetBitmap;
using Size = System.Windows.Size;
using Task = System.Threading.Tasks.Task;
using TextBlock = System.Windows.Controls.TextBlock;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace OwnTV.Desktop.App.Views;

/// <summary>What an image needs to show a channel logo.</summary>
public sealed record LogoRequest(string? Url, string Name);

/// <summary>Monogram shown while a logo loads, or when the URL is missing/invalid.</summary>
public static class ChannelLogoFallback
{
    private const int Size = 128;

    private static readonly Brush[] Palette =
    [
        ParseBrush("#4F7EF2"), ParseBrush("#2F9E74"), ParseBrush("#C2410C"),
        ParseBrush("#7C3AED"), ParseBrush("#0E7490"), ParseBrush("#B45309")
    ];

    private static readonly ConcurrentDictionary<string, ImageSource> Cache = new(StringComparer.Ordinal);

    public static ImageSource Create(string? name)
    {
        var label = LogoIdentity.Initials(name);
        var color = Palette[(int)(LogoIdentity.Hash(name ?? "?") % (uint)Palette.Length)];
        return Cache.GetOrAdd(label + color, _ => Render(label, color));
    }

    private static ImageSource Render(string label, Brush background)
    {
        var root = new Grid { Width = Size, Height = Size };
        root.Children.Add(new Ellipse { Fill = background });
        root.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = Brushes.White,
            FontSize = 52,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });

        root.Measure(new Size(Size, Size));
        root.Arrange(new Rect(0, 0, Size, Size));

        var bitmap = new RenderTargetBitmap(Size, Size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        bitmap.Freeze();
        return bitmap;
    }

    private static Brush ParseBrush(string hex) =>
        new BrushConverter().ConvertFromString(hex) as Brush ?? Brushes.SteelBlue;
}

/// <summary>Disk-backed, per-URL cache. Logos never travel in .own backups or sync payloads.</summary>
public static class ChannelLogoCache
{
    private const int MaxBytes = 2_000_000;
    private static readonly TimeSpan FailureTtl = TimeSpan.FromHours(1);

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        MaxConnectionsPerServer = 4
    })
    {
        Timeout = TimeSpan.FromSeconds(6)
    };

    static ChannelLogoCache() =>
        Client.DefaultRequestHeaders.UserAgent.ParseAdd("OwnTV/0.2.0");

    private static readonly ConcurrentDictionary<string, ImageSource> Memory = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task<ImageSource?>> Pending = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> Failures = new(StringComparer.Ordinal);

    public static async Task<ImageSource?> GetAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var key = LogoIdentity.CacheKey(url);
        if (Memory.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (Failures.TryGetValue(key, out var failedAt) &&
            DateTimeOffset.UtcNow - failedAt < FailureTtl)
        {
            return null;
        }

        var task = Pending.GetOrAdd(key, _ => LoadAsync(url, key));
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(true);
        }
        finally
        {
            Pending.TryRemove(key, out _);
        }
    }

    private static async Task<ImageSource?> LoadAsync(string url, string key)
    {
        var path = Path.Combine(AppPaths.LogosRoot, key + ".img");

        try
        {
            byte[] bytes;
            if (File.Exists(path))
            {
                bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            }
            else
            {
                using var response = await Client
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                if (response.Content.Headers.ContentLength is > MaxBytes)
                {
                    throw new InvalidDataException(TranslationSource.Instance.Get("Error.LogoTooLarge"));
                }

                bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (bytes.Length is 0 or > MaxBytes)
                {
                    throw new InvalidDataException(TranslationSource.Instance.Get("Error.InvalidLogo"));
                }

                Directory.CreateDirectory(AppPaths.LogosRoot);
                var temp = path + ".tmp";
                await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
            }

            var image = Decode(bytes);
            Memory[key] = image;
            Failures.TryRemove(key, out _);
            return image;
        }
        catch (Exception)
        {
            // Offline hosts, bad certificates and non-image payloads all fall back to the monogram.
            Failures[key] = DateTimeOffset.UtcNow;
            return null;
        }
    }

    private static ImageSource Decode(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = Size;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    // The overlay renders logos up to 120px tall; decoding at 256px keeps them sharp.
    private const int Size = 256;
}

/// <summary>Attached behavior that lazily loads a logo for any visible WPF Image.</summary>
public static class ChannelLogo
{
    public static readonly DependencyProperty RequestProperty = DependencyProperty.RegisterAttached(
        "Request",
        typeof(LogoRequest),
        typeof(ChannelLogo),
        new PropertyMetadata(null, OnRequestChanged));

    /// <summary>
    /// When true, no monogram bitmap is rendered; Source stays empty until a real logo loads,
    /// so a caller can show its own text fallback via <see cref="ShowFallbackProperty"/>.
    /// </summary>
    public static readonly DependencyProperty NoMonogramProperty = DependencyProperty.RegisterAttached(
        "NoMonogram",
        typeof(bool),
        typeof(ChannelLogo),
        new PropertyMetadata(false, OnRequestChanged));

    private static readonly DependencyPropertyKey ShowFallbackPropertyKey =
        DependencyProperty.RegisterAttachedReadOnly(
            "ShowFallback",
            typeof(bool),
            typeof(ChannelLogo),
            new PropertyMetadata(false));

    /// <summary>True while no real logo is displayed (missing URL, loading, or load failure).</summary>
    public static readonly DependencyProperty ShowFallbackProperty = ShowFallbackPropertyKey.DependencyProperty;

    private static readonly ConditionalWeakTable<Image, CancellationTokenSource> Loads = new();

    public static void SetRequest(Image element, LogoRequest? value) =>
        element.SetValue(RequestProperty, value);

    public static LogoRequest? GetRequest(Image element) =>
        (LogoRequest?)element.GetValue(RequestProperty);

    public static void SetNoMonogram(Image element, bool value) =>
        element.SetValue(NoMonogramProperty, value);

    public static bool GetNoMonogram(Image element) =>
        (bool)element.GetValue(NoMonogramProperty);

    public static bool GetShowFallback(Image element) =>
        (bool)element.GetValue(ShowFallbackProperty);

    private static void OnRequestChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not Image image)
        {
            return;
        }

        Cancel(image);

        var request = GetRequest(image);
        var noMonogram = GetNoMonogram(image);

        if (noMonogram)
        {
            // No synthetic monogram; callers render their own text fallback.
            image.Source = null;
            image.SetValue(ShowFallbackPropertyKey, true);
        }
        else
        {
            image.Source = ChannelLogoFallback.Create(request?.Name);
            image.SetValue(ShowFallbackPropertyKey, false);
        }

        if (string.IsNullOrWhiteSpace(request?.Url))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        Loads.Add(image, cts);
        _ = LoadAsync(image, request!.Url!, cts);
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

    private static async Task LoadAsync(Image image, string url, CancellationTokenSource cts)
    {
        try
        {
            var source = await ChannelLogoCache.GetAsync(url, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            if (source is null)
            {
                // Load failure: keep text fallback for callers that disabled the monogram.
                if (GetNoMonogram(image))
                {
                    image.SetValue(ShowFallbackPropertyKey, true);
                }

                return;
            }

            if (Loads.TryGetValue(image, out var current) && ReferenceEquals(current, cts))
            {
                image.Source = source;
                image.SetValue(ShowFallbackPropertyKey, false);
            }
        }
        catch (OperationCanceledException)
        {
            // Container recycled while the request was in flight.
        }
    }
}
