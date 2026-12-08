using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using OwnTV.Core.Playback;

namespace OwnTV.Infrastructure.Catalog;

public sealed record M3uEntry(
    int LineNumber,
    string Name,
    string Url,
    string? TvgId,
    string? GroupTitle,
    string? LogoUrl,
    bool IsRadio,
    string? Type = null,
    string? TvgType = null,
    bool Catchup = false,
    int CatchupDays = 0,
    string? CatchupSource = null,
    string? CatchupType = null,
    int CatchupCorrectionMin = 0,
    string? EpgChannelId = null,
    string? DirectSource = null,
    string? DrmScheme = null)
{
    /// <summary><c>type/tvg-type="series"</c> or a series group — per-episode entries grouped into shows.</summary>
    public bool IsSeries =>
        Is(Type, "series") || Is(TvgType, "series") || M3uPlaylistParser.IsSeriesGroup(GroupTitle);

    /// <summary>
    /// An explicit <c>live</c> tag always wins. Otherwise VOD tags, a movie/series group title,
    /// or an untagged single video file is a film/episode.
    /// </summary>
    public bool IsVod =>
        IsSeries ||
        Is(Type, "vod") || Is(Type, "movie") ||
        Is(TvgType, "vod") || Is(TvgType, "movie") ||
        (Type is null && TvgType is null &&
         (M3uPlaylistParser.IsProgressiveVideo(Url) || M3uPlaylistParser.IsMovieGroup(GroupTitle)));

    private static bool Is(string? value, string expected) =>
        string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Playlist-level metadata read from the <c>#EXTM3U</c> line.</summary>
public sealed record M3uHeader(string? UrlTvg);

/// <summary>
/// Streaming M3U/M3U8 parser. It never loads the playlist into memory: one entry is
/// produced per EXTINF + URL pair, so a 50k-channel file costs constant memory.
/// </summary>
public static partial class M3uPlaylistParser
{
    private static readonly string[] AudioExtensions =
    [
        ".mp3", ".aac", ".m4a", ".ogg", ".opus", ".flac", ".wma", ".mp2"
    ];

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "m4v", "mkv", "avi", "mov", "wmv", "webm", "mpg", "mpeg"
    };

    private static readonly string[] MovieGroupTerms = ["filme", "movie", "cinema", "vod"];
    private static readonly string[] SeriesGroupTerms = ["serie", "novela", "telenovela"];

    internal static bool IsMovieGroup(string? group) => HasGroupTerm(group, MovieGroupTerms);

    internal static bool IsSeriesGroup(string? group) => HasGroupTerm(group, SeriesGroupTerms);

    private static bool HasGroupTerm(string? group, string[] terms)
    {
        var folded = Fold(group);
        return folded.Length > 0 && terms.Any(term => folded.Contains(term, StringComparison.Ordinal));
    }

    /// <summary>
    /// True for a URL naming one video file. Deliberately narrow: only http/https/file or a bare
    /// path, only the last path segment's extension, and never manifest/live formats.
    /// </summary>
    public static bool IsProgressiveVideo(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var text = url.Trim();
        var end = text.IndexOfAny(['?', '#']);
        var bare = end < 0 ? text : text[..end];

        var schemeEnd = bare.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd >= 0)
        {
            var scheme = bare[..schemeEnd];
            if (!scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                !scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
                !scheme.Equals("file", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var pathStart = bare.IndexOf('/', schemeEnd + 3);
            if (pathStart < 0)
            {
                return false;
            }

            bare = bare[pathStart..];
        }

        var segment = bare[(bare.LastIndexOf('/') + 1)..];
        var dot = segment.LastIndexOf('.');
        return dot > 0 && dot < segment.Length - 1 &&
               VideoExtensions.Contains(segment[(dot + 1)..]);
    }

    [GeneratedRegex(@"([A-Za-z0-9_.-]+)=""([^""]*)""", RegexOptions.CultureInvariant)]
    private static partial Regex AttributePattern();

    public static async IAsyncEnumerable<M3uEntry> ParseAsync(
        Stream stream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default,
        Action<M3uHeader>? onHeader = null)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var reader = new StreamReader(
            stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 1 << 16,
            leaveOpen: true);

        PendingEntry? pending = null;
        string? group = null;
        var lineNumber = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            lineNumber++;
            var text = line.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (text[0] == '#')
            {
                if (text.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                {
                    var header = ParseHeader(text);
                    if (header.UrlTvg is not null)
                    {
                        onHeader?.Invoke(header);
                    }
                }
                else if (text.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
                {
                    pending = ParseExtInf(text, lineNumber);
                    group = pending.GroupTitle;
                }
                else if (text.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase))
                {
                    group = text["#EXTGRP:".Length..].Trim();
                    if (pending is not null)
                    {
                        pending.GroupTitle = string.IsNullOrWhiteSpace(group) ? pending.GroupTitle : group;
                    }
                }
                else if (text.StartsWith("#KODIPROP:", StringComparison.OrdinalIgnoreCase) && pending is not null)
                {
                    // Only the scheme is retained. licence_key/key ids must never reach the catalog.
                    var property = text["#KODIPROP:".Length..].Trim();
                    var separator = property.IndexOf('=');
                    if (separator > 0)
                    {
                        var name = property[..separator].Trim();
                        var dot = name.LastIndexOf('.');
                        if (dot >= 0)
                        {
                            name = name[(dot + 1)..];
                        }

                        var declaration = DrmPolicy.FromKodiProperty(name, property[(separator + 1)..].Trim());
                        if (declaration is not null)
                        {
                            pending.DrmScheme = DrmPolicy.Name(declaration.Scheme);
                        }
                    }
                }

                // #EXTM3U, #EXTVLCOPT, #EXT-X-* and Kodi properties carry no channel data.
                continue;
            }

            if (pending is null)
            {
                continue;
            }

            var entry = pending.ToEntry(text, group);
            pending = null;
            yield return entry;
        }
    }

    private static M3uHeader ParseHeader(string line)
    {
        string? urlTvg = null;
        foreach (Match match in AttributePattern().Matches(line))
        {
            var name = match.Groups[1].Value;
            if (urlTvg is null &&
                (name.Equals("url-tvg", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("x-tvg-url", StringComparison.OrdinalIgnoreCase)))
            {
                urlTvg = match.Groups[2].Value.Trim();
            }
        }

        return new M3uHeader(string.IsNullOrWhiteSpace(urlTvg) ? null : urlTvg);
    }

    private static PendingEntry ParseExtInf(string line, int lineNumber)
    {
        var payload = line["#EXTINF:".Length..];
        var comma = FindNameSeparator(payload);
        var attributes = comma < 0 ? payload : payload[..comma];
        var name = comma < 0 ? string.Empty : WebUtility.HtmlDecode(payload[(comma + 1)..].Trim());

        string? tvgId = null;
        string? group = null;
        string? logo = null;
        string? tvgName = null;
        string? type = null;
        string? tvgType = null;
        string? catchup = null;
        string? catchupSource = null;
        string? catchupDays = null;
        string? catchupCorrection = null;
        string? epgChannelId = null;
        string? directSource = null;

        foreach (Match match in AttributePattern().Matches(attributes))
        {
            var value = match.Groups[2].Value.Trim();
            if (value.Length == 0)
            {
                continue;
            }

            switch (match.Groups[1].Value.ToLowerInvariant())
            {
                case "tvg-id":
                    tvgId = value;
                    break;
                case "tvg-name":
                    tvgName = value;
                    break;
                case "tvg-logo":
                    logo = value;
                    break;
                case "group-title":
                    group = value;
                    break;
                case "type":
                    type = value;
                    break;
                case "tvg-type":
                    tvgType = value;
                    break;
                case "catchup":
                    catchup = value;
                    break;
                case "catchup-source":
                    catchupSource = value;
                    break;
                case "catchup-days":
                    catchupDays = value;
                    break;
                case "catchup-correction":
                case "catchup-correction-min":
                    catchupCorrection = value;
                    break;
                case "epg-channel-id":
                    epgChannelId = value;
                    break;
                case "direct-source":
                    directSource = value;
                    break;
            }
        }

        return new PendingEntry(
            lineNumber,
            string.IsNullOrWhiteSpace(name) ? tvgName ?? string.Empty : name,
            tvgId,
            group,
            logo,
            type,
            tvgType,
            catchup,
            catchupSource,
            catchupDays,
            catchupCorrection,
            epgChannelId,
            directSource,
            null);
    }

    /// <summary>Finds the comma that terminates the attribute list, ignoring quoted commas.</summary>
    private static int FindNameSeparator(string payload)
    {
        var quoted = false;
        for (var i = 0; i < payload.Length; i++)
        {
            var ch = payload[i];
            if (ch == '"')
            {
                quoted = !quoted;
            }
            else if (ch == ',' && !quoted)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool LooksLikeRadio(string? group, string name, string url)
    {
        if (Contains(group, "radio") || Contains(name, "radio"))
        {
            return true;
        }

        var path = url;
        var query = path.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0)
        {
            path = path[..query];
        }

        foreach (var extension in AudioExtensions)
        {
            if (path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;

        static bool Contains(string? value, string term) =>
            Fold(value).Contains(term, StringComparison.Ordinal);
    }

    /// <summary>Lowercase, diacritics removed: matches "Rádio" with "radio".</summary>
    private static string Fold(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
        }

        return builder.ToString();
    }

    private sealed class PendingEntry(
        int lineNumber,
        string name,
        string? tvgId,
        string? groupTitle,
        string? logoUrl,
        string? type,
        string? tvgType,
        string? catchup,
        string? catchupSource,
        string? catchupDays,
        string? catchupCorrection,
        string? epgChannelId,
        string? directSource,
        string? drmScheme)
    {
        internal string? GroupTitle { get; set; } = groupTitle;
        internal string? DrmScheme { get; set; } = drmScheme;

        internal M3uEntry ToEntry(string url, string? inheritedGroup)
        {
            var group = string.IsNullOrWhiteSpace(GroupTitle) ? inheritedGroup : GroupTitle;
            var displayName = string.IsNullOrWhiteSpace(name) ? FallbackName(url) : name;
            var catchupType = Blank(catchup);
            var hasCatchup = catchupType is not null &&
                             !catchupType.Equals("0", StringComparison.Ordinal) &&
                             !catchupType.Equals("false", StringComparison.OrdinalIgnoreCase) &&
                             !catchupType.Equals("none", StringComparison.OrdinalIgnoreCase);
            return new M3uEntry(
                lineNumber,
                displayName,
                url,
                tvgId,
                string.IsNullOrWhiteSpace(group) ? null : group.Trim(),
                logoUrl,
                LooksLikeRadio(group, displayName, url),
                type,
                tvgType,
                hasCatchup,
                Positive(catchupDays),
                Blank(catchupSource),
                catchupType,
                Integer(catchupCorrection),
                Blank(epgChannelId),
                Blank(directSource),
                Blank(DrmScheme));
        }

        private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static int Positive(string? value) =>
            int.TryParse(value, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 0;

        private static int Integer(string? value) =>
            int.TryParse(value, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;

        private static string FallbackName(string url)
        {
            var path = url;
            var query = path.IndexOf('?', StringComparison.Ordinal);
            if (query >= 0)
            {
                path = path[..query];
            }

            var slash = path.LastIndexOf('/');
            return slash >= 0 && slash < path.Length - 1 ? path[(slash + 1)..] : url;
        }
    }
}
