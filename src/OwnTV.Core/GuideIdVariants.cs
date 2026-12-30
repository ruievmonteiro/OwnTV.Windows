namespace OwnTV.Core;

/// <summary>
/// Playlist guide ids that add a picture-quality tag the guide itself leaves off: the playlist
/// asks for <c>3sat.de@sd</c>, the guide lists <c>3sat.de</c>. A guide sync stores the base
/// id's programmes under the tagged id as well, so every reader finds them under the channel's
/// own id. Ported from OwnTV_Core 1.0.73 <c>GuideIdVariants</c>.
///
/// Only quality tags count. Any other tag (<c>@schweiz</c>) may be a regional or time-shifted
/// schedule of its own and is never folded into its base. A tagged id the guide lists itself
/// keeps its own programmes. All ids are already trimmed and lower-case.
/// </summary>
public static class GuideIdVariants
{
    private static readonly HashSet<string> QualityTags = new(StringComparer.Ordinal)
    {
        "sd", "hd", "fhd", "uhd", "4k",
    };

    /// <summary>Base id → the <paramref name="wanted"/> ids that are that base with a quality tag.</summary>
    public static Dictionary<string, List<string>> ByBase(IReadOnlySet<string> wanted)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        var byBase = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var id in wanted)
        {
            var at = id.LastIndexOf('@');
            if (at > 0 && QualityTags.Contains(id[(at + 1)..]))
            {
                var baseId = id[..at];
                if (!byBase.TryGetValue(baseId, out var list))
                {
                    byBase[baseId] = list = [];
                }

                list.Add(id);
            }
        }

        return byBase;
    }

    /// <summary>
    /// The ids a programme the guide lists under <paramref name="key"/> is stored under:
    /// <paramref name="key"/> itself when it is wanted (<paramref name="wanted"/> null =
    /// everything is), plus each tagged variant of it that <paramref name="listed"/> — the
    /// guide's own channel ids — does not name.
    /// </summary>
    public static IReadOnlyList<string> Targets(
        string key,
        IReadOnlySet<string>? wanted,
        IReadOnlyDictionary<string, List<string>> byBase,
        IReadOnlySet<string> listed)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(byBase);
        ArgumentNullException.ThrowIfNull(listed);

        var own = wanted is null || wanted.Contains(key);
        var variants = byBase.TryGetValue(key, out var tagged)
            ? tagged.Where(variant => !listed.Contains(variant)).ToList()
            : null;
        if (variants is null || variants.Count == 0)
        {
            return own ? [key] : [];
        }

        return own ? [key, .. variants] : variants;
    }
}
