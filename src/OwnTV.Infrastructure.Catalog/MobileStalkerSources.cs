using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// MobileDatabase equivalent of the legacy <see cref="StalkerSources" /> repair: one catalog source
/// per Stalker portal. Older imports used <c>vod-stalker*</c> kinds (Room type <c>STALKER</c> with
/// the original kind kept in <c>windows_source_extensions.originalKind</c>) or duplicated the
/// canonical source; all rows for one normalized portal URL are grouped and merged into a single
/// canonical source in ONE transaction via <see cref="MobileLegacySourceMerge" />.
/// </summary>
public static class MobileStalkerSources
{
    public const string Kind = "stalker";

    private const string LegacyPrefix = "vod-stalker";

    /// <summary>
    /// Normalizes a portal URL for grouping: trims trailing slashes and the well-known Stalker
    /// path suffixes (`/c`, `/server`, `/stalker_portal`). Moved here in Wave 7 (was
    /// `StalkerSources.Normalize` on the legacy class, now deleted with it).
    /// </summary>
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

    /// <summary>Repairs a MobileDatabase that already contains split/duplicated Stalker sources.</summary>
    public static async Task RepairAsync(MobileDatabase database, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        await using var connection = await database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            var rows = new List<(long Id, string? Url, string? OriginalKind)>();
            await using (var read = conn.Command("""
                SELECT s.id, s.url, w.originalKind
                FROM sources s
                LEFT JOIN windows_source_extensions w ON w.sourceId = s.id
                WHERE s.type = 'STALKER'
                ORDER BY s.id
                """))
            await using (var reader = await read.ExecuteReaderAsync(token).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    rows.Add((
                        reader.GetInt64(0),
                        reader.IsDBNull(1) ? null : reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2)));
                }
            }

            var groups = rows.GroupBy(row => Normalize(row.Url), StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups)
            {
                var members = group.ToList();
                if (members.Count == 0)
                {
                    continue;
                }

                var canonicalRow = members.FirstOrDefault(IsCanonicalKind);
                var canonical = canonicalRow.Id != 0 ? canonicalRow : members.OrderBy(row => row.Id).First();
                if (!IsCanonicalKind(canonical))
                {
                    // Only legacy-kind rows exist: promote the lowest id to the canonical kind.
                    // Room type is already STALKER for both kinds; clearing the recorded legacy
                    // original kind is what makes it canonical (see MobileCatalogSource).
                    await using var promote = conn.Command("""
                        INSERT INTO windows_source_extensions (sourceId, originalKind)
                        VALUES ($id, NULL)
                        ON CONFLICT(sourceId) DO UPDATE SET originalKind = NULL
                        """).Bind("$id", canonical.Id);
                    await promote.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                var legacyIds = members
                    .Where(row => row.Id != canonical.Id)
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

    private static bool IsCanonicalKind((long Id, string? Url, string? OriginalKind) row) =>
        row.OriginalKind is null ||
        !row.OriginalKind.StartsWith(LegacyPrefix, StringComparison.OrdinalIgnoreCase);
}
