using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// Keeps one catalog source per M3U playlist: live channels, films and series share the same id.
/// Older imports used a separate <c>vod-m3u</c> source and are merged back into that source.
/// </summary>
public static class M3uSources
{
    private const string LegacyPrefix = "vod-m3u";

    public static async Task RepairAsync(
        StorageDatabase database,
        ISourceRepository sources,
        CancellationToken ct = default)
    {
        var all = await sources.ListAsync(ct).ConfigureAwait(false);
        var groups = all
            .Where(IsCanonical)
            .Concat(all.Where(IsLegacy))
            .GroupBy(Key, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var canonical = group.FirstOrDefault(IsCanonical)
                            ?? group.OrderBy(source => source.Id).First();
            if (!IsCanonical(canonical))
            {
                await PromoteAsync(database, canonical.Id, ct).ConfigureAwait(false);
            }

            var legacyIds = group
                .Where(source => source.Id != canonical.Id && IsLegacy(source))
                .Select(source => source.Id)
                .ToArray();
            await LegacySourceMerge.MergeAsync(database, canonical.Id, legacyIds, ct).ConfigureAwait(false);
        }
    }

    private static bool IsCanonical(Source source) =>
        string.Equals(source.Kind, M3uPlaylistImporter.Kind, StringComparison.OrdinalIgnoreCase);

    private static bool IsLegacy(Source source) =>
        source.Kind.StartsWith(LegacyPrefix, StringComparison.OrdinalIgnoreCase);

    private static string Key(Source source)
    {
        var origin = Normalize(source.Url ?? source.ImportOrigin);
        return origin.Length > 0
            ? origin
            : "name:" + source.Name.Trim();
    }

    private static string Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().TrimEnd('/');

    private static async Task PromoteAsync(StorageDatabase database, long id, CancellationToken ct)
    {
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sources SET kind = $kind WHERE id = $id;";
        command.Parameters.AddWithValue("$kind", M3uPlaylistImporter.Kind);
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
