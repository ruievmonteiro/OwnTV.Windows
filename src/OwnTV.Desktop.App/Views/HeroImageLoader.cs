using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows.Media.Imaging;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Full-resolution image loader for the Home hero (`HeroBackdrop`, `HeroTitleLogo`). Unlike
/// <see cref="ChannelLogoCache"/> it does NOT downscale to 256 px and does NOT share the channel-logo
/// cache: a backdrop rendered `UniformToFill` over the whole hero must stay crisp. Separate in-memory
/// cache, frozen `BitmapImage`, `BitmapCacheOption.OnLoad`.
/// </summary>
public static class HeroImageLoader
{
    private const int MaxBytes = 16_000_000;

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        MaxConnectionsPerServer = 4,
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private static readonly ConcurrentDictionary<string, System.Windows.Media.ImageSource> Memory =
        new(StringComparer.Ordinal);

    static HeroImageLoader() =>
        Client.DefaultRequestHeaders.UserAgent.ParseAdd("OwnTV/0.2.0");

    /// <summary>Loads a URL image at native resolution, or null when it cannot be fetched/decoded.</summary>
    public static async Task<System.Windows.Media.ImageSource?> LoadAsync(string url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        if (Memory.TryGetValue(uri.AbsoluteUri, out var cached))
        {
            return cached;
        }

        try
        {
            using var response = await Client
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(true);
            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength is > MaxBytes)
            {
                Debug.WriteLine($"[HEROIMG] REJECT too-large contentLength={response.Content.Headers.ContentLength} url={uri}");
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(true);
            if (bytes.Length is 0 or > MaxBytes)
            {
                Debug.WriteLine($"[HEROIMG] REJECT empty-or-too-large bytes={bytes.Length} url={uri}");
                return null;
            }

            var image = DecodeFullResolution(bytes);
            Debug.WriteLine($"[HEROIMG] OK {image.PixelWidth}x{image.PixelHeight} url={uri}");
            Memory[uri.AbsoluteUri] = image;
            return image;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HEROIMG] FAIL {ex.GetType().Name}: {ex.Message} url={uri}");
            return null;
        }
    }

    private static BitmapImage DecodeFullResolution(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        // No DecodePixelWidth/DecodePixelHeight: keep native resolution.
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
