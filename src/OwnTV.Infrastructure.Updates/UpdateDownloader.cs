using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Updates;

/// <summary>Downloads a release asset into a local directory with progress reporting.</summary>
public sealed class UpdateDownloader
{
    private static readonly string[] AllowedHosts =
    [
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    ];

    private readonly HttpClient _http;

    public UpdateDownloader(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    }

    public async Task<string> DownloadAsync(
        UpdateAsset asset,
        string directory,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        if (!string.Equals(asset.Url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !AllowedHosts.Contains(asset.Url.Host, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("O ficheiro de atualização não veio do GitHub.");
        }

        var fileName = Path.GetFileName(asset.Url.AbsolutePath);
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Nome de ficheiro de atualização inválido.");
        }

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);

        using var response = await _http.GetAsync(
            asset.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? asset.SizeBytes;
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var target = File.Create(path);

        var buffer = new byte[81920];
        long readTotal = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            readTotal += read;
            if (total > 0)
            {
                progress?.Report(Math.Clamp((double)readTotal / total, 0, 1));
            }
        }

        progress?.Report(1);
        return path;
    }
}
