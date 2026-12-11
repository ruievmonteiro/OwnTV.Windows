using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// MobileDatabase Stalker live-channel importer. The portal channel list is fetched and converted
/// before promotion; source + profile links + Live channels + categories + Windows extensions + FTS
/// + replacement/prune + merge/metadata hooks are then published in one atomic
/// <see cref="MobileCatalogUnitOfWork.PromoteSourceAsync" /> transaction. No legacy
/// StorageDatabase/owntv.db is used, and no independently committed session is opened.
///
/// Channel identity, stream references and logo resolution reuse the verified legacy
/// <see cref="StalkerCatalogImporter" /> rules, so EPG keys keep matching: the native id prefix is
/// the portal EPG key (or the channel id when the portal sends none) plus a stable portal+id hash,
/// and the stored stream reference is <c>stalker:&lt;id&gt;\n&lt;cmd&gt;</c> for the Stalker
/// resolver. VOD is handled by <see cref="MobileStalkerVodImporter" /> on the same source row.
/// </summary>
public sealed class MobileStalkerCatalogImporter(
    IStalkerPortalSource source,
    MobileDatabase database)
    : IStalkerCatalogImporter
{
    public const string Kind = MobileStalkerSources.Kind;

    /// <summary>Portal logos are often relative; make them loadable by the desktop cache. (Moved here in Wave 7 from the legacy importer.)</summary>
    public static string? ResolveLogoUrl(string? logo, string portalUrl)
    {
        if (string.IsNullOrWhiteSpace(logo))
        {
            return null;
        }

        var value = logo.Trim();
        if (Uri.TryCreate(value, UriKind.Absolute, out _))
        {
            return value;
        }

        if (!Uri.TryCreate(portalUrl, UriKind.Absolute, out var portal))
        {
            return null;
        }

        var authority = portal.GetLeftPart(UriPartial.Authority);
        var baseUrl = value.StartsWith("/", StringComparison.Ordinal)
            ? authority
            : portal.AbsolutePath.EndsWith("/", StringComparison.Ordinal)
                ? portal.AbsoluteUri
                : portal.AbsoluteUri + "/";

        return Uri.TryCreate(new Uri(baseUrl), value.TrimStart('/'), out var resolved)
            ? resolved.AbsoluteUri
            : null;
    }

    internal static string BuildNativeId(string portalUrl, StalkerChannel channel)
    {
        var identity = string.Concat(portalUrl, "\n", channel.Id);
        var hash = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)).AsSpan(0, 8));
        return string.Concat(string.IsNullOrWhiteSpace(channel.EpgKey) ? channel.Id : channel.EpgKey, "#", hash);
    }

    private readonly IStalkerPortalSource _source = source ?? throw new ArgumentNullException(nameof(source));
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    Task<PlaylistImportResult> IStalkerCatalogImporter.ImportAsync(
        StalkerImportRequest request,
        CancellationToken ct) =>
        ImportAsync(request, progress: null, ct, profileIds: null);

    public async Task<PlaylistImportResult> ImportAsync(
        StalkerImportRequest request,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default,
        IReadOnlyList<long>? profileIds = null,
        Func<SqliteConnection, long, CancellationToken, Task>? merge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? sourceMerge = null,
        Func<SqliteConnection, long, CancellationToken, Task>? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);

        var stopwatch = Stopwatch.StartNew();

        // Network read + conversion happen outside the promotion transaction.
        var channels = await _source.ListChannelsAsync(ct).ConfigureAwait(false);
        var drafts = new List<CatalogChannelDraft>(channels.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var skipped = 0;
        for (var index = 0; index < channels.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var channel = channels[index];
            var nativeId = BuildNativeId(_source.PortalUrl, channel);
            if (!seen.Add(nativeId))
            {
                skipped++;
                continue;
            }

            drafts.Add(new CatalogChannelDraft(
                nativeId,
                channel.Name,
                channel.CategoryName ?? string.Empty,
                "stalker:" + channel.Id + "\n" + channel.Cmd,
                ResolveLogoUrl(channel.LogoUrl, _source.PortalUrl),
                channel.IsRadio,
                index.ToString("D10", CultureInfo.InvariantCulture),
                EpgChannelId: string.IsNullOrWhiteSpace(channel.EpgKey) ? channel.Id : channel.EpgKey.Trim(),
                SortOrder: index));
            if ((index + 1) % 250 == 0)
            {
                progress?.Report(new PlaylistImportProgress(index + 1, drafts.Count, drafts.Count, channel.Name));
            }
        }

        var descriptor = new CatalogSourceDescriptor(
            request.SourceName,
            Kind,
            _source.PortalUrl,
            _source.PortalUrl,
            PreserveProviderConfig: true);

        var promotion = await MobileCatalogUnitOfWork.PromoteSourceAsync(
            _database,
            descriptor,
            drafts,
            [],
            [],
            ct,
            replaceVod: false,
            pruneVod: false,
            // An empty portal response never wipes the previous list (same guard as M3U/Xtream).
            replaceLive: request.ReplaceExisting && drafts.Count > 0,
            preserveProviderConfig: true,
            profileIds: profileIds,
            merge: merge,
            sourceMerge: sourceMerge,
            metadata: metadata,
            channelNameCleanup: request.NameCleanup).ConfigureAwait(false);

        stopwatch.Stop();
        progress?.Report(new PlaylistImportProgress(channels.Count, drafts.Count, drafts.Count, null));
        return new PlaylistImportResult(
            promotion.SourceId,
            promotion.LiveChannelsAttempted,
            promotion.LiveCategoriesCreated,
            skipped,
            stopwatch.Elapsed);
    }
}
