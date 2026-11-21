using System.Net;
using System.Text.Json;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Updates;

/// <summary>Reads the latest public release from the GitHub Releases API.</summary>
public sealed class GitHubReleaseSource : IUpdateSource, IDisposable
{
    public const string DefaultRepository = "ruievmonteiro/OwnTV.Windows";

    private static readonly string[] PreferredExtensions = [".zip", ".msi", ".exe"];

    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly Uri _endpoint;

    public GitHubReleaseSource(string? repository = null, HttpClient? httpClient = null)
    {
        var slug = string.IsNullOrWhiteSpace(repository) ? DefaultRepository : repository.Trim();
        if (!slug.Contains('/') || slug.StartsWith('/') || slug.EndsWith('/'))
        {
            throw new ArgumentException("Repository must be in owner/name form.", nameof(repository));
        }

        _endpoint = new Uri($"https://api.github.com/repos/{slug}/releases/latest");
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _ownsClient = httpClient is null;
    }

    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _endpoint);
        request.Headers.TryAddWithoutValidation("User-Agent", "OwnTV/1.0");
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException(
                "O GitHub recusou a consulta (limite de pedidos atingido). Tenta novamente mais tarde.");
        }

        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var release = document.RootElement;

        var tag = release.GetProperty("tag_name").GetString() ?? string.Empty;
        var assets = new List<UpdateAsset>();
        if (release.TryGetProperty("assets", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                var name = item.GetProperty("name").GetString() ?? string.Empty;
                var url = item.GetProperty("browser_download_url").GetString();
                if (string.IsNullOrWhiteSpace(name) ||
                    !Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
                    parsed.Scheme != Uri.UriSchemeHttps)
                {
                    continue;
                }

                var size = item.TryGetProperty("size", out var sizeProperty) ? sizeProperty.GetInt64() : 0;
                assets.Add(new UpdateAsset(name, parsed, size));
            }
        }

        var ordered = assets
            .Where(asset => !asset.Name.Contains("source", StringComparison.OrdinalIgnoreCase))
            .OrderBy(asset => Preference(asset.Name))
            .ThenBy(asset => asset.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var page = release.GetProperty("html_url").GetString() ?? string.Empty;
        var published = release.TryGetProperty("published_at", out var publishedProperty) &&
                        DateTimeOffset.TryParse(publishedProperty.GetString(), out var parsedPublished)
            ? parsedPublished
            : (DateTimeOffset?)null;

        return new UpdateInfo(
            tag,
            tag,
            release.TryGetProperty("name", out var nameProperty) ? nameProperty.GetString() : null,
            release.TryGetProperty("body", out var bodyProperty) ? bodyProperty.GetString() : null,
            page,
            published,
            ordered);
    }

    private static int Preference(string name)
    {
        var extension = Path.GetExtension(name);
        var index = Array.FindIndex(PreferredExtensions, item =>
            string.Equals(item, extension, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? PreferredExtensions.Length : index;
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }
}
