namespace OwnTV.Infrastructure.Stalker;

/// <summary>Resolves portal-relative artwork paths into loadable absolute URLs.</summary>
internal static class StalkerArt
{
    internal static string? ResolveUrl(string? value, string portalUrl)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var path = value.Trim();
        if (Uri.TryCreate(path, UriKind.Absolute, out _))
        {
            return path;
        }

        if (!Uri.TryCreate(portalUrl, UriKind.Absolute, out var portal))
        {
            return null;
        }

        var authority = portal.GetLeftPart(UriPartial.Authority);
        var baseUrl = path.StartsWith('/')
            ? authority
            : portal.AbsolutePath.EndsWith('/')
                ? portal.AbsoluteUri
                : portal.AbsoluteUri + "/";

        return Uri.TryCreate(new Uri(baseUrl), path.TrimStart('/'), out var resolved)
            ? resolved.AbsoluteUri
            : null;
    }
}
