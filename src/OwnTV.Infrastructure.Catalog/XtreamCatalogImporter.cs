using System.Diagnostics;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// Imports live channels, movies and series from an Xtream panel into the same catalog used by M3U
/// and Stalker sources. One panel is one source. Series episodes are loaded on demand.
/// </summary>
public sealed class XtreamCatalogImporter(
    IXtreamClient client,
    StorageDatabase database)
{
    private readonly StorageDatabase _database = database;

    /// <summary>Runs only the sections deferred as Later on an already persisted source.</summary>
    public async Task SyncRemainderAsync(
        long sourceId,
        XtreamImportRequest request,
        bool live,
        bool movies,
        bool series,
        CancellationToken ct = default)
    {
        if (!live && !movies && !series) return;

        var source = await new SqliteSourceRepository(_database).GetAsync(sourceId, ct).ConfigureAwait(false);
        if (source is null || !string.Equals(source.Kind, "xtream", StringComparison.OrdinalIgnoreCase)) return;
        if (string.IsNullOrWhiteSpace(source.Url) ||
            string.IsNullOrWhiteSpace(source.Username) ||
            string.IsNullOrWhiteSpace(source.Password))
        {
            throw new InvalidOperationException("The Xtream account was rejected by the server.");
        }

        var account = new XtreamAccount(
            source.Url,
            source.Username,
            source.Password,
            source.PreferHls,
            source.UserAgent);
        var details = await client.AccountStatusAsync(account, ct).ConfigureAwait(false);
        if (!details.AuthOk)
        {
            throw new InvalidOperationException("The Xtream account was rejected by the server.");
        }

        var backgroundRequest = request with
        {
            SourceName = source.Name,
            ServerUrl = source.Url,
            Username = source.Username,
            Password = source.Password,
            PreferHls = source.PreferHls,
            CatchupDays = source.CatchupDays,
            CatchupPreferHls = source.CatchupPreferHls,
            UserAgent = source.UserAgent,
            Referer = source.Referer,
            ServerTimeZone = source.ServerTimeZone,
            GiveUpMs = source.GiveUpMs,
            ReplaceExisting = request.ReplaceExisting,
            Live = SyncScopeChoice.Off,
            Movies = SyncScopeChoice.Off,
            Series = SyncScopeChoice.Off,
        };

        if (live)
        {
            await ImportLiveAsync(account, source.Id, backgroundRequest, progress: null, ct).ConfigureAwait(false);
        }

        if (movies)
        {
            await ImportMoviesAsync(account, source, backgroundRequest, ct).ConfigureAwait(false);
        }

        if (series)
        {
            await ImportSeriesAsync(account, source, backgroundRequest, ct).ConfigureAwait(false);
        }
    }

    public async Task<XtreamLibraryImportResult> ImportAsync(
        XtreamImportRequest request,
        IProgress<PlaylistImportProgress>? progress = null,
        CancellationToken ct = default,
        Func<long, bool, Task>? onCommitted = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ServerUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Username);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Password);

        var stopwatch = Stopwatch.StartNew();
        var serverUrl = request.ServerUrl.Trim();
        var username = request.Username.Trim();
        var password = request.Password;
        var account = new XtreamAccount(
            serverUrl,
            username,
            password,
            request.PreferHls,
            UserAgent: string.IsNullOrWhiteSpace(request.UserAgent) ? null : request.UserAgent.Trim());
        var baseUrl = XtreamUrl.Base(account);
        var writer = new CatalogWriter(_database);
        var existingSourceId = await writer.FindXtreamSourceIdAsync(baseUrl, username, ct).ConfigureAwait(false);
        var existingSource = existingSourceId is { } existingId
            ? await new SqliteSourceRepository(_database).GetAsync(existingId, ct).ConfigureAwait(false)
            : null;
        var rollback = await XtreamCatalogRollback.CaptureAsync(_database, existingSourceId, CancellationToken.None).ConfigureAwait(false);

        var created = false;
        var sourceId = 0L;

        try
        {
            var priorityLive = request.Live == SyncScopeChoice.Now;
            var priorityMovies = request.Movies == SyncScopeChoice.Now;
            var prioritySeries = request.Series == SyncScopeChoice.Now;
            var priorityAny = priorityLive || priorityMovies || prioritySeries;

            var enabledLive = request.Live != SyncScopeChoice.Off;
            var enabledMovies = request.Movies != SyncScopeChoice.Off;
            var enabledSeries = request.Series != SyncScopeChoice.Off;

            XtreamAccountDetails? details = null;
            if (priorityAny)
            {
                details = await client.AccountStatusAsync(account, ct).ConfigureAwait(false);
                if (!details.AuthOk)
                {
                    throw new InvalidOperationException("The Xtream account was rejected by the server.");
                }
            }

            var zoneId = details?.ServerTimeZone ?? request.ServerTimeZone ?? existingSource?.ServerTimeZone;
            if (details?.ServerTimeZone is { } providerZone)
            {
                zoneId = XtreamServerTimeZone.ToTimeZone(providerZone)?.Id ?? providerZone;
            }

            var sourceWrite = await writer
                .EnsureSourceWithStatusAsync(
                    new CatalogSourceDescriptor(
                        request.SourceName.Trim(),
                        "xtream",
                        baseUrl,
                        baseUrl,
                        username,
                        password,
                        string.IsNullOrWhiteSpace(request.UserAgent) ? null : request.UserAgent.Trim(),
                        string.IsNullOrWhiteSpace(request.Referer) ? null : request.Referer.Trim(),
                        request.PreferHls,
                        existingSource?.CatchupDays ?? request.CatchupDays,
                        request.CatchupPreferHls,
                        zoneId,
                        existingSource?.GiveUpMs ?? request.GiveUpMs,
                        SyncLive: enabledLive,
                        SyncMovies: enabledMovies,
                        SyncSeries: enabledSeries),
                    ct)
                .ConfigureAwait(false);
            created = sourceWrite.Created;
            sourceId = sourceWrite.Source.Id;
            await new SqliteSourceRepository(_database)
                .SaveScopeAsync(sourceId, enabledLive, enabledMovies, enabledSeries, ct)
                .ConfigureAwait(false);

            var source = sourceWrite.Source;
            var parsed = 0;
            var skipped = 0;
            var linesRead = 0;
            var categoriesWritten = 0;
            var vodTitles = 0;
            var vodEpisodes = 0;
            var vodCategories = 0;

            if (priorityLive)
            {
                var liveResult = await ImportLiveAsync(account, source.Id, request, progress, ct).ConfigureAwait(false);
                parsed = liveResult.Parsed;
                skipped = liveResult.Skipped;
                linesRead = liveResult.LinesRead;
                categoriesWritten = liveResult.Categories;
            }

            var movieResult = new VodImportResult(0, 0, 0);
            var seriesResult = new VodImportResult(0, 0, 0);
            if (priorityMovies)
            {
                movieResult = await ImportMoviesAsync(account, source, request, ct).ConfigureAwait(false);
            }

            if (prioritySeries)
            {
                seriesResult = await ImportSeriesAsync(account, source, request, ct).ConfigureAwait(false);
            }

            vodTitles = movieResult.Titles + seriesResult.Titles;
            vodEpisodes = movieResult.Episodes + seriesResult.Episodes;
            vodCategories = movieResult.Categories + seriesResult.Categories;

            var channels = new PlaylistImportResult(
                source.Id,
                parsed,
                categoriesWritten,
                skipped,
                stopwatch.Elapsed);
            progress?.Report(new PlaylistImportProgress(linesRead, parsed, parsed, null));
            var vod = new VodImportResult(vodTitles, vodEpisodes, vodCategories, [.. movieResult.Warnings, .. seriesResult.Warnings]);

            if (onCommitted is not null)
            {
                await onCommitted(source.Id, created).ConfigureAwait(false);
            }

            stopwatch.Stop();
            if (rollback is not null)
            {
                await XtreamCatalogRollback.DiscardAsync(_database, rollback, CancellationToken.None).ConfigureAwait(false);
                rollback = null;
            }

            return new XtreamLibraryImportResult(channels, vod, details ?? new XtreamAccountDetails(null, false, 0, -1, null, true, false, request.ServerTimeZone));
        }
        catch (Exception importException)
        {
            Exception? rollbackException = null;
            try
            {
                if (created)
                {
                    await XtreamCatalogRollback.RollbackCreatedAsync(_database, sourceId, CancellationToken.None).ConfigureAwait(false);
                }
                else if (rollback is not null)
                {
                    await XtreamCatalogRollback.RestoreAsync(_database, rollback, CancellationToken.None).ConfigureAwait(false);
                    await XtreamCatalogRollback.DiscardAsync(_database, rollback, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                rollbackException = ex;
            }

            if (rollbackException is not null)
            {
                throw new AggregateException("Xtream import failed and rollback failed.", importException, rollbackException);
            }

            throw;
        }
        finally
        {
            stopwatch.Stop();
        }
    }

    private async Task<(int Parsed, int Skipped, int LinesRead, int Categories)> ImportLiveAsync(
        XtreamAccount account,
        long sourceId,
        XtreamImportRequest request,
        IProgress<PlaylistImportProgress>? progress,
        CancellationToken ct)
    {
        var parsed = 0;
        var skipped = 0;
        var linesRead = 0;
        var categories = new Dictionary<string, string>(StringComparer.Ordinal);
        var incomingNativeIds = new HashSet<string>(StringComparer.Ordinal);
        var incomingCategoryNames = new HashSet<string>(StringComparer.Ordinal);

        await foreach (var category in client.CategoriesAsync(account, "live", ct).ConfigureAwait(false))
        {
            categories[category.Id] = category.Name;
        }

        using (var session = await new CatalogWriter(_database).BeginImportAsync(sourceId, replaceExistingChannels: false, ct).ConfigureAwait(false))
        {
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
                var categoryName = live.CategoryId is { } cid && categories.TryGetValue(cid, out var categoryNameFromProvider)
                    ? categoryNameFromProvider
                    : string.Empty;
                var sessionCategoryName = string.IsNullOrWhiteSpace(categoryName) ? "Sem categoria" : categoryName.Trim();
                incomingCategoryNames.Add(sessionCategoryName);
                incomingNativeIds.Add(nativeId);

                var added = session.Add(new CatalogChannelDraft(
                    nativeId,
                    live.Name.Trim(),
                    categoryName,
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

        if (request.ReplaceExisting)
        {
            await PruneLiveAsync(sourceId, incomingNativeIds, incomingCategoryNames, ct).ConfigureAwait(false);
        }

        return (parsed, skipped, linesRead, incomingCategoryNames.Count);
    }

    private async Task<VodImportResult> ImportMoviesAsync(
        XtreamAccount account,
        Source source,
        XtreamImportRequest request,
        CancellationToken ct)
    {
        var titles = new Dictionary<string, VodTitle>(StringComparer.Ordinal);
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

        return await new SqliteVodWriter(_database)
            .UpsertTitleSectionAsync(
                source.Id,
                request.SourceName,
                VodKind.Movie,
                [.. titles.Values],
                ct,
                prune: request.ReplaceExisting)
            .ConfigureAwait(false);
    }

    private async Task<VodImportResult> ImportSeriesAsync(
        XtreamAccount account,
        Source source,
        XtreamImportRequest request,
        CancellationToken ct)
    {
        var titles = new Dictionary<string, VodTitle>(StringComparer.Ordinal);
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
        }

        var result = await new SqliteVodWriter(_database)
            .UpsertTitleSectionAsync(
                source.Id,
                request.SourceName,
                VodKind.Series,
                [.. titles.Values],
                ct,
                prune: request.ReplaceExisting)
            .ConfigureAwait(false);

        await new SqliteVodWriter(_database).InvalidateEpisodeCachesAsync(source.Id, ct).ConfigureAwait(false);
        return result;
    }

    private async Task PruneLiveAsync(
        long sourceId,
        HashSet<string> incomingNativeIds,
        HashSet<string> incomingCategoryNames,
        CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);

        var existingNativeIds = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT native_id FROM channels WHERE source_id = $source AND deleted = 0;";
            command.Parameters.AddWithValue("$source", sourceId);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                existingNativeIds.Add(reader.GetString(0));
            }
        }

        var staleNativeIds = existingNativeIds.Where(id => !incomingNativeIds.Contains(id)).ToArray();
        if (ShouldPrune(existingNativeIds.Count, staleNativeIds.Length))
        {
            foreach (var nativeId in staleNativeIds)
            {
                await using var delete = connection.CreateCommand();
                delete.CommandText = "DELETE FROM channels WHERE source_id = $source AND native_id = $native;";
                delete.Parameters.AddWithValue("$source", sourceId);
                delete.Parameters.AddWithValue("$native", nativeId);
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        var existingCategories = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM categories WHERE source_id = $source;";
            command.Parameters.AddWithValue("$source", sourceId);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                existingCategories.Add(reader.GetString(0));
            }
        }

        var staleCategories = existingCategories.Where(name => !incomingCategoryNames.Contains(name)).ToArray();
        if (ShouldPrune(existingCategories.Count, staleCategories.Length))
        {
            foreach (var name in staleCategories)
            {
                await using var delete = connection.CreateCommand();
                delete.CommandText = "DELETE FROM categories WHERE source_id = $source AND name = $name;";
                delete.Parameters.AddWithValue("$source", sourceId);
                delete.Parameters.AddWithValue("$name", name);
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    public static bool ShouldPrune(int stored, int stale) =>
        stored <= 100 || stale <= stored * 0.5;
}
