using System.Text;

namespace OwnTV.Core.Files;

/// <summary>
/// A WebDAV server folder (Core 1.0.73 <c>DownloadServerProfile</c> root over
/// <c>DownloadServer.address</c>): an absolute http(s) base URL with no user-info, query or
/// fragment. Deliberately carries **no password** — credentials travel separately in
/// <see cref="WebDavCredentials"/> and live in memory only (Core seals them in the Android
/// Keystore; Windows has no equivalent vault in this codebase).
/// </summary>
public sealed record WebDavSource(Uri BaseUrl, string? Username = null)
{
    /// <summary>The validated, slash-terminated base URL.</summary>
    public Uri BaseUrl { get; } = ValidateBaseUrl(BaseUrl);

    /// <summary>The configured host: the only host this source's credentials may ever be sent to.</summary>
    public string Host => BaseUrl.Host;

    /// <summary>
    /// Builds the folder URL for <paramref name="segments"/> below the base (Core
    /// <c>DownloadServer.address</c>): each segment validated, percent-encoded, trailing slash.
    /// </summary>
    public Uri ToFolderUrl(IReadOnlyList<string> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ValidateSegments(segments);
        return segments.Count == 0
            ? BaseUrl
            : new Uri(BaseUrl, string.Join("/", segments.Select(Uri.EscapeDataString)) + "/");
    }

    /// <summary>Builds the file URL for <paramref name="name"/> inside <paramref name="segments"/>.</summary>
    public Uri ToFileUrl(IReadOnlyList<string> segments, string name)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!IsValidSegment(name))
        {
            throw new ArgumentException("Invalid WebDAV file name.", nameof(name));
        }

        return new Uri(ToFolderUrl(segments), Uri.EscapeDataString(name));
    }

    /// <summary>
    /// Core segment rule (<c>DownloadServer.validSegment</c>): non-blank, not "." or "..", and no
    /// slashes, backslashes or control characters.
    /// </summary>
    public static bool IsValidSegment(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value is not ("." or "..")
        && !value.Any(ch => ch is '/' or '\\' || ch < 32);

    /// <summary>
    /// Parses a base URL, refusing anything that is not an absolute http(s) URL without
    /// user-info, query or fragment (credentials embedded in the URL are never accepted).
    /// </summary>
    public static WebDavSource Parse(string url, string? username = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("WebDAV base URL must be absolute.", nameof(url));
        }

        return new WebDavSource(uri, username);
    }

    private static void ValidateSegments(IReadOnlyList<string> segments)
    {
        if (segments.Any(segment => !IsValidSegment(segment)))
        {
            throw new ArgumentException("Invalid WebDAV path segment.", nameof(segments));
        }
    }

    private static Uri ValidateBaseUrl(Uri baseUrl)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        if (!baseUrl.IsAbsoluteUri
            || baseUrl.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(baseUrl.UserInfo)
            || !string.IsNullOrEmpty(baseUrl.Query)
            || !string.IsNullOrEmpty(baseUrl.Fragment)
            || string.IsNullOrWhiteSpace(baseUrl.Host))
        {
            throw new ArgumentException(
                "WebDAV base URL must be an absolute http(s) URL without user-info, query or fragment.",
                nameof(baseUrl));
        }

        return baseUrl.AbsolutePath.EndsWith('/') ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");
    }
}

/// <summary>
/// Basic sign-in for a WebDAV server (Core <c>Credentials.basic</c>; Digest is not implemented
/// by the reference client either), held in memory only. Never persisted and never logged.
/// </summary>
public sealed record WebDavCredentials(string? Username, string? Password)
{
    /// <summary>
    /// Safe by construction: the password is always redacted (same rule as SMB credentials).
    /// </summary>
    public override string ToString() =>
        $"WebDavCredentials {{ Username = {Username ?? ""}, Password = *** }}";
}

/// <summary>Builds the HTTP Basic Authorization value for <see cref="WebDavCredentials"/>.</summary>
public static class WebDavAuth
{
    /// <summary>The <c>Basic …</c> header value, or null without a username (anonymous access).</summary>
    public static string? HeaderValue(WebDavCredentials? credentials)
    {
        if (string.IsNullOrWhiteSpace(credentials?.Username))
        {
            return null;
        }

        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.Username}:{credentials.Password ?? string.Empty}"));
        return $"Basic {token}";
    }
}

/// <summary>
/// A WebDAV request failure. Carries the HTTP status when the server answered; the message
/// never contains credentials or request headers.
/// </summary>
public sealed class WebDavException(int? statusCode, string message) : IOException(message)
{
    public int? StatusCode { get; } = statusCode;
}
