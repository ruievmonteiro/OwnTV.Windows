namespace OwnTV.Core.Domain;

/// <summary>
/// Resolves the optional provider label entered at import time. A URL becomes both
/// the display name and the source URL, so re-imports target the same provider.
/// </summary>
public static class ProviderIdentity
{
    public static bool IsUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
         uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    public static (string Name, string? Url) Resolve(string? provider, string fallbackName)
    {
        var label = provider?.Trim();
        if (string.IsNullOrWhiteSpace(label))
        {
            return (fallbackName, null);
        }

        return IsUrl(label) ? (label, label) : (label, null);
    }
}
