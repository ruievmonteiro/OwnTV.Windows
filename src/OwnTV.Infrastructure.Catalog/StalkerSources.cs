using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// Keeps one catalog source per Stalker portal: live channels and VOD share the same id.
/// Older imports used <c>vod-stalker*</c> kinds and are merged back into that source.
/// </summary>
public static class StalkerSources
{
    public const string Kind = "stalker";

    private const string LegacyPrefix = "vod-stalker";

    /// <summary>Repairs catalogs that already contain a split Stalker source.</summary>
    public static async Task RepairAsync(
        StorageDatabase database,
        ISourceRepository sources,
        CancellationToken ct = default)
    {
        var all = await sources.ListAsync(ct).ConfigureAwait(false);
        var groups = all
            .Where(IsStalkerSource)
            .Concat(all.Where(IsLegacySource))
            .GroupBy(source => Normalize(source.Url), StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var canonical = group.FirstOrDefault(IsStalkerSource)
                            ?? group.OrderBy(source => source.Id).First();
            if (!IsStalkerSource(canonical))
            {
                await PromoteAsync(database, canonical.Id, ct).ConfigureAwait(false);
            }

            await MergeLegacyAsync(database, group.ToArray(), canonical.Id, canonical.Url, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Moves VOD rows and local state from legacy portal sources into the canonical one.</summary>
    public static async Task MergeLegacyAsync(
        StorageDatabase database,
        IReadOnlyList<Source> sources,
        long canonicalId,
        string? portalUrl,
        CancellationToken ct = default)
    {
        var normalized = Normalize(portalUrl);
        var legacyIds = sources
            .Where(source => source.Id != canonicalId && IsLegacySource(source) &&
                             string.Equals(Normalize(source.Url), normalized, StringComparison.OrdinalIgnoreCase))
            .Select(source => source.Id)
            .ToArray();
        await LegacySourceMerge.MergeAsync(database, canonicalId, legacyIds, ct).ConfigureAwait(false);
    }

    private static bool IsStalkerSource(Source source) =>
        string.Equals(source.Kind, Kind, StringComparison.OrdinalIgnoreCase);

    private static bool IsLegacySource(Source source) =>
        source.Kind.StartsWith(LegacyPrefix, StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        var value = url.Trim().TrimEnd('/');
        foreach (var suffix in new[] { "/c", "/server", "/stalker_portal" })
        {
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                value = value[..^suffix.Length].TrimEnd('/');
            }
        }

        return value;
    }

    private static async Task PromoteAsync(StorageDatabase database, long id, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sources SET kind = $kind WHERE id = $id;";
        command.Parameters.AddWithValue("$kind", Kind);
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
