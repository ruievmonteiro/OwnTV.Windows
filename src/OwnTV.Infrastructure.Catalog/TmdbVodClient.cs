using System.Globalization;
using System.Text.Json;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// Optional TMDB enrichment and Trending feed. Disabled when no API key is stored in
/// Settings → VOD. Failures are deliberately soft: the local catalog always remains usable.
/// </summary>
public sealed class TmdbVodClient(IVodLibraryStore store, HttpClient? http = null)
    : ITmdbVodClient, ITmdbTrendingClient
{
    private const string Base = "https://api.themoviedb.org/3";
    private const string Images = "https://image.tmdb.org/t/p";
    private readonly IVodLibraryStore _store = store;
    private readonly HttpClient _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>TMDB language tag used for search and detail requests.</summary>
    public string Language { get; set; } = "en-US";

    public async Task<VodMetadata?> FindAsync(
        string title,
        int? year,
        VodKind kind,
        CancellationToken ct = default)
    {
        var key = await _store.GetSettingAsync("tmdbKey", ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        try
        {
            var searchUrl = string.Concat(
                Base,
                kind == VodKind.Series ? "/search/tv?api_key=" : "/search/movie?api_key=",
                Uri.EscapeDataString(key),
                "&query=", Uri.EscapeDataString(title),
                (year is null ? string.Empty : "&year=" + year.Value.ToString(CultureInfo.InvariantCulture)),
                "&language=", Uri.EscapeDataString(Language));
            using var search = JsonDocument.Parse(await _http.GetStringAsync(searchUrl, ct).ConfigureAwait(false));
            var results = search.RootElement.TryGetProperty("results", out var array) &&
                          array.ValueKind == JsonValueKind.Array
                ? array.EnumerateArray().FirstOrDefault()
                : default;
            if (results.ValueKind != JsonValueKind.Object ||
                !results.TryGetProperty("id", out var idElement))
            {
                return null;
            }

            var id = idElement.GetRawText().Trim('"');
            return await DetailsAsync(key, id, kind, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<bool> IsConfiguredAsync(CancellationToken ct = default)
    {
        var key = await _store.GetSettingAsync("tmdbKey", ct).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(key);
    }

    /// <summary>Checks an API key without persisting it; used by the Settings → VOD test button.</summary>
    public async Task<bool> VerifyKeyAsync(string apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return false;
        }

        try
        {
            var url = string.Concat(
                Base,
                "/configuration?api_key=",
                Uri.EscapeDataString(apiKey.Trim()));
            using var document = JsonDocument.Parse(await _http.GetStringAsync(url, ct).ConfigureAwait(false));
            return document.RootElement.TryGetProperty("images", out _);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<TrendingCandidate>> TrendingAsync(
        VodKind kind,
        int page,
        CancellationToken ct = default)
    {
        var key = await _store.GetSettingAsync("tmdbKey", ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(key) || page < 1)
        {
            return [];
        }

        try
        {
            var url = string.Concat(
                Base,
                kind == VodKind.Series ? "/trending/tv/day?page=" : "/trending/movie/day?page=",
                page.ToString(CultureInfo.InvariantCulture),
                "&language=", Uri.EscapeDataString(Language),
                "&api_key=", Uri.EscapeDataString(key));
            using var document = JsonDocument.Parse(await _http.GetStringAsync(url, ct).ConfigureAwait(false));
            if (!document.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var items = new List<TrendingCandidate>();
            var index = 0;
            foreach (var item in results.EnumerateArray())
            {
                index++;
                if (!item.TryGetProperty("id", out var idElement) ||
                    !idElement.TryGetInt32(out var tmdbId) ||
                    tmdbId <= 0)
                {
                    continue;
                }

                var title = kind == VodKind.Series
                    ? Text(item, "name") ?? Text(item, "original_name")
                    : Text(item, "title") ?? Text(item, "original_title");
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var original = kind == VodKind.Series
                    ? Text(item, "original_name")
                    : Text(item, "original_title");
                var date = kind == VodKind.Series
                    ? Text(item, "first_air_date")
                    : Text(item, "release_date");

                items.Add(new TrendingCandidate(
                    tmdbId,
                    kind,
                    title,
                    string.IsNullOrWhiteSpace(original) || original == "null" ||
                    string.Equals(original, title, StringComparison.Ordinal)
                        ? null
                        : original,
                    YearFromDate(date),
                    Text(item, "overview"),
                    Image(ImagePath(item, "poster_path"), "w500"),
                    Image(ImagePath(item, "backdrop_path"), BackdropSize),
                    Double(item, "vote_average"),
                    Double(item, "popularity") ?? 0,
                    (page - 1) * 20 + index));
            }

            return items;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return [];
        }
    }

    public async Task<VodMetadata?> DetailsAsync(
        int tmdbId,
        VodKind kind,
        CancellationToken ct = default)
    {
        var key = await _store.GetSettingAsync("tmdbKey", ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        try
        {
            return await DetailsAsync(key, tmdbId.ToString(CultureInfo.InvariantCulture), kind, ct)
                .ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<VodMetadata?> DetailsAsync(
        string key,
        string id,
        VodKind kind,
        CancellationToken ct)
    {
        var detailUrl = string.Concat(
            Base,
            kind == VodKind.Series ? "/tv/" : "/movie/",
            Uri.EscapeDataString(id),
            "?api_key=", Uri.EscapeDataString(key),
            "&language=", Uri.EscapeDataString(Language),
            "&append_to_response=", AppendResponseClause(),
            ImageLangParam(),
            // videoLangParam identical to OwnTV_Mobile core
            "&include_video_language=" + VideoLangParam());
        using var detail = JsonDocument.Parse(await _http.GetStringAsync(detailUrl, ct).ConfigureAwait(false));
        var root = detail.RootElement;

        var logoPath = ParseLogoPath(root, PreferredImageLanguage());
        System.Diagnostics.Debug.WriteLine($"[TMDB] Details id={id} kind={kind} hasImages={root.TryGetProperty("images", out _)} logoPath={logoPath ?? "<null>"}");
        return new VodMetadata(
            string.Empty,
            id,
            Image(ImagePath(root, "poster_path"), "w500"),
            Image(ImagePath(root, "backdrop_path"), BackdropSize),
            ParseOverview(root),
            Genres(root),
            Cast(root),
            Trailer(root),
            Double(root, "vote_average"),
            Year(root, kind),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Image(logoPath, "w500"));
    }

    private static int? YearFromDate(string? value) =>
        value is { Length: >= 4 } &&
        int.TryParse(value.AsSpan(0, 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var year)
            ? year
            : null;

    private static string? ImagePath(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? Image(string? path, string size) =>
        string.IsNullOrWhiteSpace(path) || path == "null"
            ? null
            : string.Concat(Images, "/", size, EnsureLeadingSlash(path));

    // Backdrop size matches OwnTV_Mobile `MetadataImages.backdrop(..., size="w1280")`.
    private const string BackdropSize = "w1280";

    /// <summary>TMDB image `include_image_language`: base + en + null (textless art), base first.</summary>
    private string ImageLangParam()
    {
        var baseLang = PreferredImageLanguage();
        return "&include_image_language=" +
            (baseLang is not null && !string.Equals(baseLang, "en", StringComparison.OrdinalIgnoreCase)
                ? baseLang + ",en,null"
                : "en,null");
    }

    /// <summary>`include_video_language`, same as OwnTV_Mobile: base,en,null.</summary>
    private string VideoLangParam()
    {
        var baseLang = PreferredImageLanguage();
        return baseLang is not null && !string.Equals(baseLang, "en", StringComparison.OrdinalIgnoreCase)
            ? baseLang + ",en,null"
            : "en,null";
    }

    /// <summary>Details `append_to_response`: translations are requested only for a non-English
    /// preferred language (Core 1.0.73 overview fallback), mirroring its details URL.</summary>
    private string AppendResponseClause() => AppendResponseClauseFor(PreferredImageLanguage());

    internal static string AppendResponseClauseFor(string? baseLang)
    {
        var normalizedBase = baseLang?.Split('-', '_')[0].Trim();
        return !string.IsNullOrEmpty(normalizedBase) &&
               !string.Equals(normalizedBase, "en", StringComparison.OrdinalIgnoreCase)
            ? "credits,external_ids,videos,images,translations"
            : "credits,external_ids,videos,images";
    }

    /// <summary>
    /// Primary localized overview, or the English translation bundled via
    /// `append_to_response=translations` when a non-English TMDB entry has no localized
    /// overview. Prefers `en-US`, otherwise the first `en` entry with a non-blank overview.
    /// </summary>
    internal static string? ParseOverview(JsonElement root)
    {
        var primary = NonBlankText(root, "overview");
        if (primary is not null)
        {
            return primary;
        }

        if (!root.TryGetProperty("translations", out var translations) ||
            translations.ValueKind != JsonValueKind.Object ||
            !translations.TryGetProperty("translations", out var entries) ||
            entries.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? fallback = null;
        foreach (var entry in entries.EnumerateArray())
        {
            if (!string.Equals(Text(entry, "iso_639_1"), "en", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!entry.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var overview = NonBlankText(data, "overview");
            if (overview is null)
            {
                continue;
            }

            if (string.Equals(Text(entry, "iso_3166_1"), "US", StringComparison.OrdinalIgnoreCase))
            {
                return overview;
            }

            fallback ??= overview;
        }

        return fallback;
    }

    private static string? NonBlankText(JsonElement root, string name)
    {
        var value = Text(root, name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private string? PreferredImageLanguage()
    {
        var lang = Language;
        if (string.IsNullOrWhiteSpace(lang))
        {
            return null;
        }

        var baseLang = lang.Split('-', '_')[0].Trim();
        return baseLang.Length == 0 ? null : baseLang;
    }

    /// <summary>
    /// Best title logo, identical to OwnTV_Mobile `parseLogoPath`: images.logos, skip `.svg`, rank
    /// preferred language then en then textless then other, widest wins. Null when none.
    /// </summary>
    private static string? ParseLogoPath(JsonElement root, string? preferredLang)
    {
        if (!root.TryGetProperty("images", out var images) ||
            !images.TryGetProperty("logos", out var logos) ||
            logos.ValueKind != JsonValueKind.Array)
        {
            System.Diagnostics.Debug.WriteLine($"[TMDB] ParseLogoPath no images.logos array");
            return null;
        }

        System.Diagnostics.Debug.WriteLine($"[TMDB] ParseLogoPath logos count={logos.GetArrayLength()}");

        string? best = null;
        var bestRank = int.MaxValue;
        var bestWidth = -1;
        var preferred = string.IsNullOrWhiteSpace(preferredLang) ||
                        string.Equals(preferredLang, "en", StringComparison.OrdinalIgnoreCase)
            ? null
            : preferredLang;

        foreach (var logo in logos.EnumerateArray())
        {
            var path = Text(logo, "file_path");
            if (string.IsNullOrWhiteSpace(path) || path == "null" ||
                path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var lang = Text(logo, "iso_639_1");
            lang = string.IsNullOrWhiteSpace(lang) || lang == "null" ? null : lang;
            var rank = preferred is not null && string.Equals(lang, preferred, StringComparison.OrdinalIgnoreCase)
                ? 0
                : string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase)
                    ? 1
                    : lang is null
                        ? 2
                        : 3;
            var width = logo.TryGetProperty("width", out var w) && w.ValueKind == JsonValueKind.Number &&
                        w.TryGetInt32(out var widthValue)
                ? widthValue
                : 0;

            if (rank < bestRank || (rank == bestRank && width > bestWidth))
            {
                best = path;
                bestRank = rank;
                bestWidth = width;
            }
        }

        return best;
    }

    private static string EnsureLeadingSlash(string path) =>
        path.StartsWith('/') ? path : string.Concat("/", path);

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double? Double(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) &&
        number > 0
            ? number
            : null;

    private static int? Year(JsonElement root, VodKind kind)
    {
        var field = kind == VodKind.Series ? "first_air_date" : "release_date";
        var value = Text(root, field);
        return value is { Length: >= 4 } && int.TryParse(value.AsSpan(0, 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var year)
            ? year
            : null;
    }

    private static string? Genres(JsonElement root)
    {
        if (!root.TryGetProperty("genres", out var values) || values.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var names = values.EnumerateArray()
            .Select(item => Text(item, "name"))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToArray();
        return names.Length == 0 ? null : JsonSerializer.Serialize(names);
    }

    private static string? Cast(JsonElement root)
    {
        if (!root.TryGetProperty("credits", out var credits) ||
            !credits.TryGetProperty("cast", out var values) ||
            values.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var names = values.EnumerateArray()
            .Select(item => Text(item, "name"))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Take(12)
            .ToArray();
        return names.Length == 0 ? null : JsonSerializer.Serialize(names);
    }

    private static string? Trailer(JsonElement root)
    {
        if (!root.TryGetProperty("videos", out var videos) ||
            !videos.TryGetProperty("results", out var values) ||
            values.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var item in values.EnumerateArray())
        {
            if (string.Equals(Text(item, "type"), "Trailer", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Text(item, "site"), "YouTube", StringComparison.OrdinalIgnoreCase))
            {
                return Text(item, "key");
            }
        }

        return null;
    }
}
