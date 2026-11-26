using System.Globalization;

namespace OwnTV.Core.Ports;

/// <summary>Shared parsing for list-valued general preferences.</summary>
public static class GeneralSettingsValues
{
    public static IReadOnlyList<long> ParseCategoryOrder(string value) => value
        .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(part => long.TryParse(
            part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : (long?)null)
        .Where(id => id.HasValue)
        .Select(id => id!.Value)
        .ToList();
}
