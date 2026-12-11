using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// Imports the live channel list of a Stalker portal into the local catalog.
/// The EPG key from the portal map becomes the native id prefix, so the M4
/// programme cache keeps matching these channels.
/// </summary>
public sealed class StalkerCatalogImporter(
    StorageDatabase database,
    IStalkerPortalSource source) : IStalkerCatalogImporter
{
    private readonly StorageDatabase _database = database;
    private readonly IStalkerPortalSource _source = source;

    public async Task<PlaylistImportResult> ImportAsync(
        StalkerImportRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);

        var stopwatch = Stopwatch.StartNew();
        var channels = await _source.ListChannelsAsync(ct).ConfigureAwait(false);
        var writer = new CatalogWriter(_database);
        var catalogSource = await writer.EnsureSourceAsync(
            new CatalogSourceDescriptor(
                request.SourceName,
                StalkerSources.Kind,
                _source.PortalUrl,
                _source.PortalUrl,
                PreserveProviderConfig: true),
            ct).ConfigureAwait(false);

        using var session = await writer
            .BeginImportAsync(catalogSource.Id, request.ReplaceExisting, ct, request.NameCleanup)
            .ConfigureAwait(false);

        var skipped = 0;
        for (var index = 0; index < channels.Count; index++)
        {
            var channel = channels[index];
            if (!session.Add(new CatalogChannelDraft(
                    BuildNativeId(_source.PortalUrl, channel),
                    channel.Name,
                    channel.CategoryName ?? string.Empty,
                    "stalker:" + channel.Id + "\n" + channel.Cmd,
                    ResolveLogoUrl(channel.LogoUrl, _source.PortalUrl),
                    channel.IsRadio,
                    index.ToString("D10", CultureInfo.InvariantCulture))))
            {
                skipped++;
            }
        }

        session.Commit();
        stopwatch.Stop();
        return new PlaylistImportResult(
            catalogSource.Id,
            session.ChannelsWritten,
            session.CategoriesWritten,
            skipped,
            stopwatch.Elapsed);
    }

    /// <summary>Portal logos are often relative; make them loadable by the desktop cache.</summary>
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
            SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 8));
        return string.Concat(string.IsNullOrWhiteSpace(channel.EpgKey) ? channel.Id : channel.EpgKey, "#", hash);
    }
}
