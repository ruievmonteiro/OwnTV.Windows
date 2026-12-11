using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// MobileDatabase equivalent of the legacy <see cref="M3uSources" /> repair: one catalog source per
/// M3U playlist. Older VOD-only imports used a separate <c>vod-m3u</c> source (Room type <c>M3U</c>
/// with the original kind kept in <c>windows_source_extensions.originalKind</c>); it is merged back
/// into the canonical source in ONE transaction via <see cref="MobileLegacySourceMerge" />.
/// Grouping key mirrors the legacy repair: normalized URL (or import origin), else source name.
/// </summary>
public static class MobileM3uSources
{
    private const string LegacyPrefix = "vod-m3u";

    /// <summary>Repairs a MobileDatabase that already contains split/duplicated M3U sources.</summary>
    public static async Task RepairAsync(MobileDatabase database, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var rows = new List<(long Id, string Name, string? Url, string? ImportOrigin, string? OriginalKind)>();
            await using (var read = conn.Command("""
                SELECT s.id, s.name, s.url, w.importOrigin, w.originalKind
                FROM sources s
                LEFT JOIN windows_source_extensions w ON w.sourceId = s.id
                WHERE s.type = 'M3U'
                ORDER BY s.id
                """))
            await using (var reader = await read.ExecuteReaderAsync(token).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    rows.Add((
                        reader.GetInt64(0),
                        reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4)));
                }
            }

            var groups = rows
                .Where(row => IsCanonical(row) || IsLegacy(row))
                .GroupBy(Key, StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups)
            {
                var members = group.ToList();
                var canonicalRow = members.FirstOrDefault(IsCanonical);
                var canonical = canonicalRow.Id != 0 ? canonicalRow : members.OrderBy(row => row.Id).First();
                if (!IsCanonical(canonical))
                {
                    // Only legacy-kind rows exist: promote the lowest id to the canonical kind.
                    // Room type is already M3U for both kinds; clearing the recorded legacy
                    // original kind is what makes it canonical (see MobileCatalogSource).
                    await using var promote = conn.Command("""
                        INSERT INTO windows_source_extensions (sourceId, originalKind)
                        VALUES ($id, NULL)
                        ON CONFLICT(sourceId) DO UPDATE SET originalKind = NULL
                        """).Bind("$id", canonical.Id);
                    await promote.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                var legacyIds = members
                    .Where(row => row.Id != canonical.Id && IsLegacy(row))
                    .Select(row => row.Id)
                    .ToArray();
                if (legacyIds.Length > 0)
                {
                    await MobileLegacySourceMerge.MergeSourcesOnConnectionAsync(conn, canonical.Id, legacyIds, token)
                        .ConfigureAwait(false);
                }
            }
        }, ct).ConfigureAwait(false);
    }

    private static bool IsCanonical((long Id, string Name, string? Url, string? ImportOrigin, string? OriginalKind) row) =>
        row.OriginalKind is null ||
        !row.OriginalKind.StartsWith(LegacyPrefix, StringComparison.OrdinalIgnoreCase);

    private static bool IsLegacy((long Id, string Name, string? Url, string? ImportOrigin, string? OriginalKind) row) =>
        row.OriginalKind is not null &&
        row.OriginalKind.StartsWith(LegacyPrefix, StringComparison.OrdinalIgnoreCase);

    private static string Key((long Id, string Name, string? Url, string? ImportOrigin, string? OriginalKind) row)
    {
        var origin = Normalize(string.IsNullOrWhiteSpace(row.Url) ? row.ImportOrigin : row.Url);
        return origin.Length > 0 ? origin : "name:" + row.Name.Trim();
    }

    private static string Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().TrimEnd('/');
}
