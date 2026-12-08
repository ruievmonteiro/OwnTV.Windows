using System.Runtime.CompilerServices;
using System.Text.Json;
using OwnTV.Core.F2;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// Read-only Xtream panel client. One instance is bound to one <see cref="HttpClient"/> so the app's
/// proxy settings can be applied when the client is built. Credentials only travel in request URLs.
/// </summary>
public sealed class XtreamClient(HttpClient http) : IXtreamClient
{
    public async Task<XtreamAccountDetails> AccountStatusAsync(XtreamAccount account, CancellationToken ct = default)
    {
        using var document = await ReadJsonAsync(XtreamUrl.Account(account), ct, account.UserAgent).ConfigureAwait(false);
        return XtreamCatalogParser.Account(document.RootElement);
    }

    public async Task<bool> IsXtreamAccountAsync(XtreamAccount account, CancellationToken ct = default)
    {
        try
        {
            var status = await AccountStatusAsync(account, ct).ConfigureAwait(false);
            return status.AuthOk;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async IAsyncEnumerable<XtreamCategory> CategoriesAsync(
        XtreamAccount account,
        string kind,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var action = kind.ToLowerInvariant() switch
        {
            "vod" or "movie" => "get_vod_categories",
            "series" => "get_series_categories",
            _ => "get_live_categories",
        };
        await foreach (var item in ArrayAsync(XtreamUrl.Api(account, action), ct, account.UserAgent).ConfigureAwait(false))
        {
            yield return XtreamCatalogParser.Category(item);
        }
    }

    public async IAsyncEnumerable<XtreamLiveStream> LiveStreamsAsync(
        XtreamAccount account,
        string? categoryId = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var extra = Category(categoryId);
        await foreach (var item in ArrayAsync(XtreamUrl.Api(account, "get_live_streams", extra), ct, account.UserAgent).ConfigureAwait(false))
        {
            yield return XtreamCatalogParser.Live(item);
        }
    }

    public async IAsyncEnumerable<XtreamVod> VodStreamsAsync(
        XtreamAccount account,
        string? categoryId = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var extra = Category(categoryId);
        await foreach (var item in ArrayAsync(XtreamUrl.Api(account, "get_vod_streams", extra), ct, account.UserAgent).ConfigureAwait(false))
        {
            yield return XtreamCatalogParser.Vod(item);
        }
    }

    public async IAsyncEnumerable<XtreamSeries> SeriesAsync(
        XtreamAccount account,
        string? categoryId = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var extra = Category(categoryId);
        await foreach (var item in ArrayAsync(XtreamUrl.Api(account, "get_series", extra), ct, account.UserAgent).ConfigureAwait(false))
        {
            yield return XtreamCatalogParser.Series(item);
        }
    }

    public async Task<IReadOnlyList<XtreamEpisode>> EpisodesAsync(
        XtreamAccount account,
        string seriesId,
        CancellationToken ct = default)
    {
        var extra = $"&series_id={Uri.EscapeDataString(seriesId)}";
        using var document = await ReadJsonAsync(XtreamUrl.Api(account, "get_series_info", extra), ct, account.UserAgent).ConfigureAwait(false);
        return XtreamCatalogParser.Episodes(document.RootElement);
    }

    public async Task<IReadOnlyList<XtreamScheduleEntry>> ScheduleAsync(
        XtreamAccount account,
        string streamId,
        CancellationToken ct = default)
    {
        var extra = $"&stream_id={Uri.EscapeDataString(streamId)}";
        using var document = await ReadJsonAsync(XtreamUrl.Api(account, "get_simple_data_table", extra), ct, account.UserAgent).ConfigureAwait(false);
        return XtreamCatalogParser.Schedule(document.RootElement, archivedOnly: true);
    }

    public async Task<IReadOnlyList<XtreamScheduleEntry>> ShortEpgAsync(
        XtreamAccount account,
        string streamId,
        int limit,
        CancellationToken ct = default)
    {
        var extra = $"&stream_id={Uri.EscapeDataString(streamId)}&limit={Math.Clamp(limit, 1, 100)}";
        using var document = await ReadJsonAsync(XtreamUrl.Api(account, "get_short_epg", extra), ct, account.UserAgent).ConfigureAwait(false);
        return XtreamCatalogParser.Schedule(document.RootElement, archivedOnly: false);
    }

    public async Task<HlsProbeResult> ProbeHlsAsync(
        XtreamAccount account,
        string? knownStreamId = null,
        CancellationToken ct = default)
    {
        var streamId = knownStreamId;
        if (string.IsNullOrWhiteSpace(streamId))
        {
            await foreach (var live in LiveStreamsAsync(account, null, ct).ConfigureAwait(false))
            {
                streamId = live.StreamId;
                break;
            }
        }
        if (string.IsNullOrWhiteSpace(streamId))
        {
            return new HlsProbeResult(HlsProbeKind.Inconclusive, Reason: "no stream");
        }

        var url = XtreamUrl.Live(account, streamId, hls: true);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 4095);
        if (!string.IsNullOrWhiteSpace(account.UserAgent))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", account.UserAgent.Trim());
        }
        try
        {
            using var response = await http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (code is 458 or 509)
            {
                return new HlsProbeResult(HlsProbeKind.Busy, code);
            }
            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var buffer = new byte[512];
                var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                var head = System.Text.Encoding.UTF8.GetString(buffer, 0, read).TrimStart();
                var served = head.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase);
                return new HlsProbeResult(
                    served ? HlsProbeKind.Served : HlsProbeKind.Inconclusive,
                    code,
                    served ? null : "not an HLS playlist");
            }
            return new HlsProbeResult(HlsProbeKind.NotServed, code);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            return new HlsProbeResult(HlsProbeKind.Inconclusive, Reason: "request failed");
        }
    }

    private static string Category(string? id) =>
        string.IsNullOrWhiteSpace(id) ? string.Empty : $"&category_id={Uri.EscapeDataString(id)}";

    private async IAsyncEnumerable<JsonElement> ArrayAsync(
        string url,
        [EnumeratorCancellation] CancellationToken ct,
        string? userAgent = null)
    {
        await using var stream = await ReadStreamAsync(url, ct, userAgent).ConfigureAwait(false);
        await foreach (var item in XtreamCatalogParser.ArrayAsync(stream, ct).ConfigureAwait(false))
        {
            yield return item.Clone();
        }
    }

    private async Task<JsonDocument> ReadJsonAsync(string url, CancellationToken ct, string? userAgent = null)
    {
        await using var stream = await ReadStreamAsync(url, ct, userAgent).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task<Stream> ReadStreamAsync(string url, CancellationToken ct, string? userAgent = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(userAgent))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent.Trim());
        }

        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var code = (int)response.StatusCode;
            response.Dispose();
            throw new HttpRequestException($"Xtream request failed with {(code is 458 or 509 ? "busy" : code.ToString())}.");
        }
        return new ResponseStream(response, await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
    }

    private sealed class ResponseStream(HttpResponseMessage response, Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            inner.ReadAsync(buffer, offset, count, ct);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            inner.ReadAsync(buffer, ct);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            response.Dispose();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
