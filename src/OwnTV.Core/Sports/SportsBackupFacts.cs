using System.Globalization;
using System.Text.Json;
using OwnTV.Core.Ports;

namespace OwnTV.Core.Sports;

/// <summary>
/// Sports settings travel as additive Windows facts in the existing v28 Settings section. Core
/// blocks stay opaque, <c>payload=21</c> is untouched and an older backup without these facts
/// restores with default Sports settings.
/// </summary>
public static class SportsBackupFacts
{
    public const string Prefix = "sportscfg:";
    public const string LegacyBlock = "sportsConfigs";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static IReadOnlyList<Fact> ToFacts(
        IReadOnlyDictionary<int, SportsConfig> configs,
        long nowMs,
        string deviceId) => configs
        .Where(pair => pair.Value is not null)
        .Select(pair => new Fact(
            Prefix + pair.Key.ToString(CultureInfo.InvariantCulture),
            pair.Value.ToJson(),
            nowMs,
            deviceId,
            false))
        .ToArray();

    public static Dictionary<int, SportsConfig> FromFacts(IEnumerable<Fact> facts)
    {
        var result = new Dictionary<int, SportsConfig>();
        foreach (var fact in facts
                     .Where(fact => fact.EntityKey.StartsWith(Prefix, StringComparison.Ordinal))
                     .OrderBy(fact => fact.UpdatedAtUtcMs))
        {
            if (int.TryParse(fact.EntityKey[Prefix.Length..], out var profileId) &&
                profileId > 0)
            {
                result[profileId] = SportsConfig.FromJson(fact.Json);
            }
        }

        return result;
    }
}
