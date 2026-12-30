using System.Globalization;
using System.Text;
using System.Xml.Linq;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// PROPFIND client mirroring Core's <c>DownloadServer</c> WebDAV rules: Depth 1 listings that
/// must answer 207, a 2 MB folder cap, entries confined to the requested folder on the
/// configured host, Basic auth only, and redirects never followed (Core builds its client with
/// <c>followRedirects(false)</c> — a redirect is an error here, so credentials can never be
/// carried to an unexpected host). TLS validation is the platform default and is never relaxed.
/// </summary>
public sealed class WebDavFileSystem : IWebDavFileSystem
{
    private const int MaxFolderBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private const string PropertiesBody =
        """<?xml version="1.0"?><propfind xmlns="DAV:"><prop><resourcetype/><getcontentlength/><getlastmodified/><quota-available-bytes/></prop></propfind>""";

    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;

    public WebDavFileSystem(HttpClient? http = null, TimeSpan? timeout = null)
    {
        _http = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<FileListing> ListFolderAsync(
        WebDavSource source, IReadOnlyList<string> segments, WebDavCredentials? credentials, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        var folderUrl = source.ToFolderUrl(segments);
        var listed = await PropfindAsync(folderUrl, depth: 1, credentials, ct).ConfigureAwait(false);

        var folderSegments = DecodedSegments(folderUrl);
        var entries = new List<LocalFile>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in listed)
        {
            if (!Uri.TryCreate(folderUrl, entry.Href, out var child)
                || child.Scheme != folderUrl.Scheme
                || !string.Equals(child.Host, folderUrl.Host, StringComparison.OrdinalIgnoreCase)
                || child.Port != folderUrl.Port
                || !string.IsNullOrEmpty(child.UserInfo))
            {
                continue;
            }

            var childSegments = DecodedSegments(child);
            if (childSegments.Count != folderSegments.Count + 1
                || !childSegments.Take(folderSegments.Count).SequenceEqual(folderSegments))
            {
                continue;
            }

            var name = childSegments[^1];
            var kind = FileListing.Classify(name, entry.Collection);
            if (kind is null || !seenNames.Add(name))
            {
                continue;
            }

            entries.Add(new LocalFile(
                child.AbsoluteUri,
                name,
                kind.Value,
                entry.Collection ? null : entry.Size,
                entry.ModifiedAtMs));
        }

        return new FileListing(entries);
    }

    public async Task<long?> GetFileSizeAsync(
        WebDavSource source, string fileUrl, WebDavCredentials? credentials, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileUrl);
        if (!Uri.TryCreate(fileUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != source.BaseUrl.Scheme
            || !string.Equals(uri.Host, source.Host, StringComparison.OrdinalIgnoreCase)
            || uri.Port != source.BaseUrl.Port)
        {
            throw new ArgumentException("The file URL is not on the configured WebDAV host.", nameof(fileUrl));
        }

        try
        {
            var listed = await PropfindAsync(uri, depth: 0, credentials, ct).ConfigureAwait(false);
            return listed.FirstOrDefault(entry => !entry.Collection)?.Size;
        }
        catch (WebDavException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<ListedEntry>> PropfindAsync(
        Uri url, int depth, WebDavCredentials? credentials, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(PropfindMethod, url);
        request.Headers.TryAddWithoutValidation("Depth", depth.ToString(CultureInfo.InvariantCulture));
        if (WebDavAuth.HeaderValue(credentials) is { } authorization)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        request.Content = new StringContent(PropertiesBody, Encoding.UTF8, "application/xml");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The WebDAV server did not answer in time.");
        }
        catch (HttpRequestException)
        {
            throw new WebDavException(null, "The WebDAV server could not be reached.");
        }

        using (response)
        {
            if ((int)response.StatusCode != 207)
            {
                throw new WebDavException((int)response.StatusCode, DescribeStatus((int)response.StatusCode));
            }

            var body = await ReadLimitedAsync(response, ct).ConfigureAwait(false);
            return ParseListing(body);
        }
    }

    private static readonly HttpMethod PropfindMethod = new("PROPFIND");

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            memory.Write(buffer, 0, read);
            if (memory.Length > MaxFolderBytes)
            {
                throw new WebDavException(null, "The WebDAV folder listing is too large.");
            }
        }

        return Encoding.UTF8.GetString(memory.ToArray());
    }

    private static IReadOnlyList<ListedEntry> ParseListing(string xml)
    {
        var document = XDocument.Parse(xml, LoadOptions.None);
        var entries = new List<ListedEntry>();
        foreach (var response in document.Descendants().Where(element => element.Name.LocalName == "response"))
        {
            var href = ChildText(response, "href");
            if (string.IsNullOrWhiteSpace(href))
            {
                continue;
            }

            var collection = response.Descendants().Any(element => element.Name.LocalName == "collection");
            long? size = long.TryParse(ChildText(response, "getcontentlength")?.Trim(), out var parsed) && parsed >= 0
                ? parsed
                : null;
            long? modified = null;
            if (DateTimeOffset.TryParseExact(
                    ChildText(response, "getlastmodified")?.Trim(),
                    "R",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var when))
            {
                modified = when.ToUnixTimeMilliseconds();
            }

            entries.Add(new ListedEntry(href.Trim(), collection, collection ? null : size, modified));
        }

        return entries;
    }

    // Core's pull parser reads at any depth inside the response (propstat/prop nesting varies
    // by server), taking the first match — descendants, not just direct children.
    private static string? ChildText(XElement parent, string localName) =>
        parent.Descendants().FirstOrDefault(element => element.Name.LocalName == localName)?.Value;

    private static List<string> DecodedSegments(Uri uri) =>
        uri.AbsolutePath.Split('/')
            .Where(segment => segment.Length > 0)
            .Select(Uri.UnescapeDataString)
            .ToList();

    private static string DescribeStatus(int status) => status switch
    {
        401 => "WebDAV authentication failed.",
        403 or 404 => "The WebDAV folder is unavailable.",
        301 or 302 or 303 or 307 or 308 => "The WebDAV server answered with a redirect, which is not followed.",
        >= 500 => "The WebDAV server failed to answer the folder request.",
        _ => "The WebDAV server refused the folder request.",
    };

    private sealed record ListedEntry(string Href, bool Collection, long? Size, long? ModifiedAtMs);
}
