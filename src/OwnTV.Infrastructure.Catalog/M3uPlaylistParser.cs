using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace OwnTV.Infrastructure.Catalog;

public sealed record M3uEntry(
    int LineNumber,
    string Name,
    string Url,
    string? TvgId,
    string? GroupTitle,
    string? LogoUrl,
    bool IsRadio);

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

    [GeneratedRegex(@"([A-Za-z0-9_.-]+)=""([^""]*)""", RegexOptions.CultureInvariant)]
    private static partial Regex AttributePattern();

    public static async IAsyncEnumerable<M3uEntry> ParseAsync(
        Stream stream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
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
                if (text.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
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

                // #EXTM3U, #EXTVLCOPT, #KODIPROP and #EXT-X-* carry no channel data.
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
            }
        }

        return new PendingEntry(
            lineNumber,
            string.IsNullOrWhiteSpace(name) ? tvgName ?? string.Empty : name,
            tvgId,
            group,
            logo);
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
        string? logoUrl)
    {
        internal string? GroupTitle { get; set; } = groupTitle;

        internal M3uEntry ToEntry(string url, string? inheritedGroup)
        {
            var group = string.IsNullOrWhiteSpace(GroupTitle) ? inheritedGroup : GroupTitle;
            var displayName = string.IsNullOrWhiteSpace(name) ? FallbackName(url) : name;
            return new M3uEntry(
                lineNumber,
                displayName,
                url,
                tvgId,
                string.IsNullOrWhiteSpace(group) ? null : group.Trim(),
                logoUrl,
                LooksLikeRadio(group, displayName, url));
        }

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
