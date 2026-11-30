using System.Diagnostics;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// Imports live channels, movies and series from an Xtream panel into the same catalog used by M3U
/// and Stalker sources. One panel is one source, matching the mobile core.
/// </summary>
public sealed class XtreamCatalogImporter(
    IXtreamClient client,
    StorageDatabase database)
{
    private readonly StorageDatabase _database = database;

    public async Task<XtreamLibraryImportResult> ImportAsync(
        XtreamImportRequest request,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ServerUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Username);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Password);

        var stopwatch = Stopwatch.StartNew();
        var account = new XtreamAccount(request.ServerUrl.Trim(), request.Username.Trim(), request.Password.Trim(), request.PreferHls);
        var details = await client.AccountStatusAsync(account, ct).ConfigureAwait(false);
        if (!details.AuthOk)
        {
            throw new InvalidOperationException("The Xtream account was rejected by the server.");
        }

        var zoneId = XtreamServerTimeZone.ToTimeZone(details.ServerTimeZone)?.Id ?? request.ServerTimeZone;
        var writer = new CatalogWriter(_database);
        var source = await writer.EnsureSourceAsync(
            new CatalogSourceDescriptor(
                request.SourceName.Trim(),
                "xtream",
                XtreamUrl.Base(account),
                XtreamUrl.Base(account),
                account.Username,
                account.Password,
                request.UserAgent,
                request.Referer,
                request.PreferHls,
                request.CatchupDays,
                request.CatchupPreferHls,
                zoneId,
                request.GiveUpMs),
            ct).ConfigureAwait(false);

        var parsed = 0;
        var skipped = 0;
        var linesRead = 0;
        var categories = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var session = await writer
                   .BeginImportAsync(source.Id, request.ReplaceExisting, ct, request.NameCleanup)
                   .ConfigureAwait(false))
        {
            await foreach (var category in client.CategoriesAsync(account, "live", ct).ConfigureAwait(false))
            {
                categories[category.Id] = category.Name;
            }

            await foreach (var live in client.LiveStreamsAsync(account, null, ct).ConfigureAwait(false))
            {
                linesRead++;
                if (string.IsNullOrWhiteSpace(live.StreamId) || string.IsNullOrWhiteSpace(live.Name))
                {
                    skipped++;
                    continue;
                }

                var epgKey = string.IsNullOrWhiteSpace(live.EpgChannelId) ? live.Name.Trim() : live.EpgChannelId.Trim();
                var nativeId = $"{epgKey}#xtream:{live.StreamId}";
                var added = session.Add(new CatalogChannelDraft(
                    nativeId,
                    live.Name.Trim(),
                    live.CategoryId is { } cid && categories.TryGetValue(cid, out var categoryName)
                        ? categoryName
                        : string.Empty,
                    XtreamUrl.Live(account, live.StreamId, account.PreferHls),
                    live.Icon,
                    false,
                    live.Number?.ToString("0000", System.Globalization.CultureInfo.InvariantCulture) ?? live.Name.Trim(),
                    live.Archive || request.CatchupDays > 0,
                    live.ArchiveDays > 0 ? live.ArchiveDays : request.CatchupDays,
                    null,
                    "xtream",
                    0,
                    live.EpgChannelId,
                    live.DirectSource));
                if (!added)
                {
                    skipped++;
                    continue;
                }

                parsed++;
                if (parsed % 250 == 0)
                {
                    progress?.Report(new PlaylistImportProgress(linesRead, parsed, parsed, live.Name));
                }
            }

            session.Commit();
        }

        stopwatch.Stop();
        var channels = new PlaylistImportResult(
            source.Id,
            parsed,
            categories.Count,
            skipped,
            stopwatch.Elapsed);
        progress?.Report(new PlaylistImportProgress(linesRead, parsed, parsed, null));

        var vod = await ImportVodAsync(account, source, request, progress, ct).ConfigureAwait(false);
        return new XtreamLibraryImportResult(channels, vod, details);
    }

    private async Task<VodImportResult> ImportVodAsync(
        XtreamAccount account,
        Source source,
        XtreamImportRequest request,
        IProgress<PlaylistImportProgress>? progress,
        CancellationToken ct)
    {
        var titles = new Dictionary<string, VodTitle>(StringComparer.Ordinal);
        var episodes = new Dictionary<string, VodEpisode>(StringComparer.Ordinal);

        var movieCategories = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var category in client.CategoriesAsync(account, "vod", ct).ConfigureAwait(false))
        {
            movieCategories[category.Id] = category.Name;
        }
        await foreach (var movie in client.VodStreamsAsync(account, null, ct).ConfigureAwait(false))
        {
            if (string.IsNullOrWhiteSpace(movie.StreamId)) continue;
            var nativeId = "movie:" + movie.StreamId;
            titles.TryAdd(nativeId, new VodTitle(
                new VodKey(source.Id, nativeId),
                VodKind.Movie,
                movie.Name.Trim(),
                movie.CategoryId is { } cid && movieCategories.TryGetValue(cid, out var name) ? name : "Movies",
                XtreamUrl.Movie(account, movie.StreamId, movie.ContainerExtension),
                movie.Icon,
                null,
                null,
                movie.Rating,
                null,
                movie.Plot,
                null,
                movie.Added ?? 0,
                request.SourceName));
        }

        var seriesCategories = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var category in client.CategoriesAsync(account, "series", ct).ConfigureAwait(false))
        {
            seriesCategories[category.Id] = category.Name;
        }
        await foreach (var series in client.SeriesAsync(account, null, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(series.SeriesId)) continue;
            var nativeId = "series:" + series.SeriesId;
            titles.TryAdd(nativeId, new VodTitle(
                new VodKey(source.Id, nativeId),
                VodKind.Series,
                series.Name.Trim(),
                series.CategoryId is { } cid && seriesCategories.TryGetValue(cid, out var name) ? name : "Series",
                string.Empty,
                series.Cover,
                null,
                series.Year,
                series.Rating,
                null,
                series.Plot,
                null,
                series.Added ?? series.LastModified ?? 0,
                request.SourceName));

            var seriesKey = new VodKey(source.Id, nativeId);
            foreach (var episode in await client.EpisodesAsync(account, series.SeriesId, ct).ConfigureAwait(false))
            {
                if (string.IsNullOrWhiteSpace(episode.Id)) continue;
                episodes.TryAdd("e:" + episode.Id, new VodEpisode(
                    "e:" + episode.Id,
                    seriesKey,
                    Math.Max(1, episode.SeasonNumber),
                    Math.Max(1, episode.EpisodeNumber),
                    episode.Title.Trim(),
                    XtreamUrl.Episode(account, episode.Id, episode.ContainerExtension),
                    episode.ImageUrl,
                    null,
                    null,
                    episode.AirDateMs is { } at
                        ? DateTimeOffset.FromUnixTimeMilliseconds(at).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                        : null));
            }
            progress?.Report(new PlaylistImportProgress(0, titles.Count, titles.Count, series.Name));
        }

        return await new SqliteVodWriter(_database)
            .UpsertSourceAsync(source.Id, request.SourceName, [.. titles.Values], [.. episodes.Values], ct, prune: request.ReplaceExisting)
            .ConfigureAwait(false);
    }
}
