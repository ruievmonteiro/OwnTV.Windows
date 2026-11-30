namespace OwnTV.Core.Playback;

/// <summary>DRM schemes a playlist can declare through Kodi's inputstream.adaptive properties.</summary>
public enum DrmScheme
{
    None,
    Widevine,
    ClearKey,
    PlayReady,
    FairPlay,
    Unknown,
}

/// <summary>
/// Only the scheme is kept. Licence URLs, key ids and key material are never stored in the catalog,
/// written to a log or sent to another device: mpv has no DRM path, so the declaration is used only
/// to refuse a protected stream explicitly instead of playing it unprotected.
/// </summary>
public sealed record DrmDeclaration(DrmScheme Scheme);

/// <summary>Reads and classifies KODIPROP DRM declarations without retaining secrets.</summary>
public static class DrmPolicy
{
    public const string LicenseTypeProperty = "license_type";
    public const string LicenseKeyProperty = "license_key";
    public const string UnsupportedErrorCode = "drm.unsupported";

    public static DrmDeclaration? FromKodiProperty(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var property = key[(key.LastIndexOf('.') + 1)..];
        if (!string.Equals(property, LicenseTypeProperty, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var text = value.Trim();
        var scheme = text.Contains("widevine", StringComparison.OrdinalIgnoreCase) ? DrmScheme.Widevine
            : text.Contains("clearkey", StringComparison.OrdinalIgnoreCase) ? DrmScheme.ClearKey
            : text.Contains("playready", StringComparison.OrdinalIgnoreCase) ? DrmScheme.PlayReady
            : text.Contains("fairplay", StringComparison.OrdinalIgnoreCase) ||
              text.Contains("com.apple.fps", StringComparison.OrdinalIgnoreCase) ? DrmScheme.FairPlay
            : DrmScheme.Unknown;
        return new DrmDeclaration(scheme);
    }

    /// <summary>True when mpv cannot honour the declaration and playback must be refused.</summary>
    public static bool IsUnsupported(DrmScheme scheme) => scheme != DrmScheme.None;

    public static string Name(DrmScheme scheme) => scheme switch
    {
        DrmScheme.Widevine => "Widevine",
        DrmScheme.ClearKey => "ClearKey",
        DrmScheme.PlayReady => "PlayReady",
        DrmScheme.FairPlay => "FairPlay",
        DrmScheme.Unknown => "DRM",
        _ => string.Empty,
    };

    public static string? ParseScheme(string? value) =>
        string.IsNullOrWhiteSpace(value) || !Enum.TryParse<DrmScheme>(value, ignoreCase: true, out var scheme) ||
        scheme == DrmScheme.None
            ? null
            : scheme.ToString();

    public static DrmScheme Parse(string? value) =>
        Enum.TryParse<DrmScheme>(value, ignoreCase: true, out var scheme) ? scheme : DrmScheme.None;
}
