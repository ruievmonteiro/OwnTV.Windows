using System.Net.Http.Headers;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Application.Vod;

/// <summary>Serial HTTP download queue with pause/resume and SQLite-backed state.</summary>
public sealed class VodDownloadService : IVodDownloadService, IAsyncDisposable
{
    private const int BufferSize = 64 * 1024;

    private readonly IVodDownloadStore _store;
    private readonly HttpClient _http;
    private readonly string _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<long, CancellationTokenSource> _active = new();
    private readonly List<VodDownload> _items = [];

    public VodDownloadService(IVodDownloadStore store, string directory, HttpClient? http = null)
    {
        _store = store;
        _directory = directory;
        Directory.CreateDirectory(directory);
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public event EventHandler? Changed;

    /// <summary>When true, downloads wait for an active Wi-Fi interface before starting.</summary>
    public bool WifiOnly { get; set; }

    /// <summary>Platform probe supplied by the shell; true means the current link is not Wi-Fi.</summary>
    public Func<bool>? IsMeteredConnection { get; set; }

    public string MeteredError { get; set; } = "Waiting for Wi-Fi.";

    public IReadOnlyList<VodDownload> Downloads => _items;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var items = await _store.ListAsync(ct).ConfigureAwait(false);
        _items.Clear();
        _items.AddRange(items);

        // Queued and downloading rows cannot survive a process restart; retry them.
        foreach (var item in _items.Where(i => i.State is VodDownloadState.Queued or VodDownloadState.Downloading).ToArray())
        {
            await UpdateAsync(item with { State = VodDownloadState.Queued, BytesDone = 0, Error = null }, ct).ConfigureAwait(false);
            _ = RunAsync(item with { State = VodDownloadState.Queued, BytesDone = 0, Error = null });
        }
    }

    public async Task<VodDownload> EnqueueAsync(
        string itemKey,
        string title,
        string url,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        var safeName = string.Concat(title.Where(ch => !char.IsControl(ch) && ch is not '/' and not '\\' and not ':'))
            .Trim();
        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = "download";
        }

        var target = Path.Combine(_directory, safeName + ".mp4");
        var download = await _store.AddAsync(new VodDownload(
            0, itemKey, title, url, target, VodDownloadState.Queued, null, 0, null, 0), ct).ConfigureAwait(false);
        _items.Insert(0, download);
        Changed?.Invoke(this, EventArgs.Empty);
        _ = RunAsync(download);
        return download;
    }

    public async Task PauseAsync(long id, CancellationToken ct = default)
    {
        if (_active.TryGetValue(id, out var source))
        {
            source.Cancel();
        }

        var item = _items.FirstOrDefault(i => i.Id == id);
        if (item is not null)
        {
            await UpdateAsync(item with { State = VodDownloadState.Paused }, ct).ConfigureAwait(false);
        }
    }

    public async Task ResumeAsync(long id, CancellationToken ct = default)
    {
        var item = _items.FirstOrDefault(i => i.Id == id);
        if (item is null)
        {
            return;
        }

        var resume = item with { State = VodDownloadState.Queued, Error = null };
        await UpdateAsync(resume, ct).ConfigureAwait(false);
        _ = RunAsync(resume);
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        var item = _items.FirstOrDefault(i => i.Id == id);
        if (item is null)
        {
            return;
        }

        if (_active.TryGetValue(id, out var source))
        {
            source.Cancel();
        }

        try
        {
            if (File.Exists(item.TargetPath))
            {
                File.Delete(item.TargetPath);
            }
        }
        catch (IOException)
        {
            // Keep the row so the user can retry cleanup later.
        }

        await _store.DeleteAsync(id, ct).ConfigureAwait(false);
        _items.Remove(item);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task RunAsync(VodDownload download)
    {
        if (WifiOnly && IsMeteredConnection?.Invoke() == true)
        {
            await UpdateAsync(
                download with { State = VodDownloadState.Paused, Error = MeteredError },
                default).ConfigureAwait(false);
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        var source = new CancellationTokenSource();
        _active[download.Id] = source;
        try
        {
            var current = await UpdateAsync(download with { State = VodDownloadState.Downloading }, default).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, current.Url);
            if (current.BytesDone > 0)
            {
                request.Headers.Range = new RangeHeaderValue(current.BytesDone, null);
            }

            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, source.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var append = response.StatusCode == System.Net.HttpStatusCode.PartialContent && current.BytesDone > 0;
            var total = response.Content.Headers.ContentLength + (append ? current.BytesDone : 0);
            var fileMode = append ? FileMode.Append : FileMode.Create;
            await using var file = new FileStream(current.TargetPath, fileMode, FileAccess.Write, FileShare.Read, BufferSize, true);
            await using var input = await response.Content.ReadAsStreamAsync(source.Token).ConfigureAwait(false);
            var buffer = new byte[BufferSize];
            var written = append ? current.BytesDone : 0L;
            var lastReport = 0L;

            while (true)
            {
                var read = await input.ReadAsync(buffer, source.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await file.WriteAsync(buffer.AsMemory(0, read), source.Token).ConfigureAwait(false);
                written += read;
                if (written - lastReport >= 512 * 1024)
                {
                    lastReport = written;
                    await UpdateAsync(current with { BytesDone = written, BytesTotal = total }, default).ConfigureAwait(false);
                }
            }

            await UpdateAsync(
                current with { State = VodDownloadState.Completed, BytesDone = written, BytesTotal = total },
                default).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            var paused = _items.FirstOrDefault(i => i.Id == download.Id);
            if (paused is not null && paused.State == VodDownloadState.Downloading)
            {
                await UpdateAsync(paused with { State = VodDownloadState.Paused }, default).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            var failed = _items.FirstOrDefault(i => i.Id == download.Id);
            if (failed is not null)
            {
                await UpdateAsync(failed with { State = VodDownloadState.Failed, Error = ex.Message }, default).ConfigureAwait(false);
            }
        }
        finally
        {
            _active.Remove(download.Id);
            source.Dispose();
            _gate.Release();
        }
    }

    private async Task<VodDownload> UpdateAsync(VodDownload download, CancellationToken ct)
    {
        await _store.UpdateAsync(download, ct).ConfigureAwait(false);
        var index = _items.FindIndex(i => i.Id == download.Id);
        if (index >= 0)
        {
            _items[index] = download;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return download;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var source in _active.Values)
        {
            source.Cancel();
            source.Dispose();
        }

        _active.Clear();
        _http.Dispose();
        _gate.Dispose();
    }
}
