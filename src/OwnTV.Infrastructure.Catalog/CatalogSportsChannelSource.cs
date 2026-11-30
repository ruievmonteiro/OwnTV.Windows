using OwnTV.Core.Ports;
using OwnTV.Core.Sports;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// Reads the local channel catalog and guide so Sports can look for a live feed without
/// contacting a provider or introducing a second playback engine.
/// </summary>
public sealed class CatalogSportsChannelSource : ISportsChannelSource
{
    private static readonly string[] SportWords =
    {
        "soccer", "football", "basketball", "tennis", "cricket", "racing", "formula", "hockey",
        "baseball", "golf", "rugby", "mma", "ufc", "volleyball", "lacrosse", "futebol", "basquetebol",
        "ténis", "tenis", "críquete", "criquete", "automobilismo", "hóquei", "hoquei", "golfe",
    };

    private readonly IChannelQuery _channels;
    private readonly IProgrammeQuery _programmes;

    public CatalogSportsChannelSource(IChannelQuery channels, IProgrammeQuery programmes)
    {
        _channels = channels;
        _programmes = programmes;
    }

    public async Task<IReadOnlyList<SportsChannel>> ListAsync(
        long matchesBeforeMs,
        long matchesAfterMs,
        CancellationToken ct = default)
    {
        var guide = await _channels.ListGuideChannelsAsync(null, null, ct).ConfigureAwait(false);
        var from = DateTimeOffset.FromUnixTimeMilliseconds(matchesBeforeMs);
        var to = DateTimeOffset.FromUnixTimeMilliseconds(matchesAfterMs);
        var titles = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (guide.Count > 0 && to > from)
        {
            await foreach (var programme in _programmes.StreamAsync(
                               new GuideWindow(
                                   guide.Select(channel => channel.EpgKey).ToArray(),
                                   from,
                                   to),
                               ct).ConfigureAwait(false))
            {
                titles.TryAdd(programme.ChannelKey, programme.Title);
            }
        }

        return guide.Select(channel =>
        {
            var title = titles.GetValueOrDefault(channel.EpgKey);
            var name = channel.Name;
            var sports = title is not null && LooksSporty(title);
            return new SportsChannel(
                name,
                Country(name),
                Language(name),
                SportsRules.QualityRank(name),
                sports,
                sports ? title : null,
                new OwnTV.Core.Domain.Channel(
                    channel.Id,
                    channel.Name,
                    channel.CategoryId,
                    channel.StreamUrl,
                    channel.LogoUrl,
                    channel.IsRadio,
                    DrmScheme: channel.DrmScheme));
        }).ToArray();
    }

    private static bool LooksSporty(string title)
    {
        var words = SportsRules.NormalizeWords(title);
        return words.Any(word => SportWords.Contains(word, StringComparer.OrdinalIgnoreCase));
    }

    private static string? Country(string name)
    {
        var words = SportsRules.NormalizeWords(name);
        return words.FirstOrDefault(word => word.Length == 2 && word.All(char.IsAsciiLetterUpper));
    }

    private static string? Language(string name)
    {
        var words = SportsRules.NormalizeWords(name);
        return words.FirstOrDefault(word => word is "pt" or "en" or "es" or "de" or "fr" or "it");
    }
}
