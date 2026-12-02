using OwnTV.Application.Ports;
using OwnTV.Core.Download;
using OwnTV.Core.Domain;
using OwnTV.Core.Playback;
using OwnTV.Core.Ports;
using OwnTV.Core.Recording;

namespace OwnTV.Application.Recording;

/// <summary>
/// Captures one plain HTTP(S) live stream to a local <c>.ts</c> file until its programme ends.
/// mpv remains the only playback engine; this writes bytes only and never decodes them.
/// </summary>
public sealed class RecordingEngine
{
    private readonly IRecordingStore _store;
    private readonly IPlaybackUrlResolver _resolver;
    private readonly HttpClient _http;
    private readonly string _directory;
    private readonly Dictionary<long, CancellationTokenSource> _active = new();

    public RecordingEngine(
        IRecordingStore store,
        IPlaybackUrlResolver resolver,
        string directory,
        HttpClient? http = null)
    {
        _store = store;
        _resolver = resolver;
        _directory = directory;
        Directory.CreateDirectory(_directory);
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public event EventHandler<LocalRecording>? Changed;

    /// <summary>Looks up a channel by the same key used in <see cref="RecordingSchedule.ChannelKey"/>.</summary>
    public Func<string, Channel?>? ChannelLookup { get; set; }

    /// <summary>Active captures, resolved without blocking the caller thread.</summary>
    public async Task<IReadOnlyList<LocalRecording>> ListActiveAsync(CancellationToken ct = default)
    {
        var items = new List<LocalRecording>();
        foreach (var key in _active.Keys.ToArray())
        {
            if (await _store.GetByScheduleAsync(key, ct).ConfigureAwait(false) is { } item)
            {
                items.Add(item);
            }
        }

        return items;
    }

    /// <summary>Starts one capture, or returns the existing row for that schedule.</summary>
    public async Task<LocalRecording?> StartAsync(RecordingSchedule schedule, CancellationToken ct = default)
    {
        var existing = await _store.GetByScheduleAsync(schedule.Id, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        var channel = ChannelLookup?.Invoke(schedule.ChannelKey);
        if (channel is null)
        {
            return await RefuseAsync(schedule, RecordingErrors.ChannelMissing, ct).ConfigureAwait(false);
        }

        if (DrmPolicy.IsUnsupported(DrmPolicy.Parse(channel.DrmScheme)))
        {
            return await RefuseAsync(
                schedule,
                RecordingErrors.Drm + "|" + DrmPolicy.Name(DrmPolicy.Parse(channel.DrmScheme)),
                ct).ConfigureAwait(false);
        }

        // A Stalker play token is single-use and belongs to playback, not to a long capture.
        if (channel.StreamUrl.StartsWith("stalker:", StringComparison.OrdinalIgnoreCase))
        {
            return await RefuseAsync(schedule, RecordingErrors.ProviderLink, ct).ConfigureAwait(false);
        }

        var safeName = string.Concat(schedule.Title.Where(ch => !char.IsControl(ch) && ch is not '/' and not '\\' and not ':'))
            .Trim();
        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = "recording";
        }

        var target = Path.Combine(
            _directory,
            safeName + "-" + DateTimeOffset.FromUnixTimeMilliseconds(schedule.StartUtcMs).ToString("yyyyMMdd-HHmm", System.Globalization.CultureInfo.InvariantCulture) + ".ts");
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(target)) ?? _directory);
        if (!RecordingRules.HasEnoughSpace(drive.AvailableFreeSpace))
        {
            return await RefuseAsync(schedule, RecordingErrors.NoSpace, ct).ConfigureAwait(false);
        }

        ResolvedPlayback playback;
        try
        {
            playback = await _resolver.ResolveAsync(channel, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return await RefuseAsync(schedule, RecordingErrors.ResolveFailed + "|" + ex.Message, ct).ConfigureAwait(false);
        }

        if (!Uri.TryCreate(playback.Url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            return await RefuseAsync(schedule, RecordingErrors.NotHttp, ct).ConfigureAwait(false);
        }

        var recording = await _store.AddAsync(
            new LocalRecording(
                0,
                schedule.Id,
                schedule.ChannelKey,
                schedule.ChannelName,
                schedule.Title,
                target,
                LocalRecordingState.Recording,
                schedule.StartUtcMs,
                schedule.EndUtcMs,
                UpdatedAtUtcMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ct).ConfigureAwait(false);
        Changed?.Invoke(this, recording);

        var source = new CancellationTokenSource();
        _active[schedule.Id] = source;
        _ = CaptureAsync(recording, playback, source);
        return recording;
    }

    /// <summary>Stops one active capture early, keeping everything written so far.</summary>
    public void Stop(long scheduleId)
    {
        if (_active.TryGetValue(scheduleId, out var source))
        {
            source.Cancel();
        }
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
        await ValueTask.CompletedTask.ConfigureAwait(false);
    }

    private async Task<LocalRecording> RefuseAsync(RecordingSchedule schedule, string reason, CancellationToken ct)
    {
        var row = await _store.AddAsync(
            new LocalRecording(
                0,
                schedule.Id,
                schedule.ChannelKey,
                schedule.ChannelName,
                schedule.Title,
                string.Empty,
                LocalRecordingState.Refused,
                schedule.StartUtcMs,
                schedule.EndUtcMs,
                Error: reason,
                UpdatedAtUtcMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ct).ConfigureAwait(false);
        Changed?.Invoke(this, row);
        return row;
    }

    private async Task CaptureAsync(LocalRecording recording, ResolvedPlayback playback, CancellationTokenSource source)
    {
        var token = source.Token;
        var written = 0L;
        var lastReport = 0L;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, playback.Url);
            if (!string.IsNullOrWhiteSpace(playback.UserAgent))
            {
                request.Headers.TryAddWithoutValidation("User-Agent", playback.UserAgent);
            }

            if (!string.IsNullOrWhiteSpace(playback.Referer))
            {
                request.Headers.TryAddWithoutValidation("Referer", playback.Referer);
            }

            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (DownloadPolicy.IsProviderRefusal((int)response.StatusCode))
            {
                throw new InvalidOperationException("HTTP " + (int)response.StatusCode + " from provider.");
            }

            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var file = new FileStream(
                recording.TargetPath, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, true);
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (RecordingRules.ShouldStop(now, recording.EndUtcMs))
                {
                    break;
                }

                var read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                written += read;
                var tick = Environment.TickCount64;
                if (tick - lastReport >= 250)
                {
                    lastReport = tick;
                    await ReportAsync(recording, written, LocalRecordingState.Recording, null).ConfigureAwait(false);
                }
            }

            var usable = RecordingRules.IsUsable(written);
            await ReportAsync(
                recording,
                written,
                usable ? LocalRecordingState.Completed : LocalRecordingState.Failed,
                usable ? null : RecordingErrors.TooShort).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await ReportAsync(
                recording,
                written,
                RecordingRules.IsUsable(written) ? LocalRecordingState.Completed : LocalRecordingState.Failed,
                RecordingRules.IsUsable(written) ? null : RecordingErrors.StoppedEarly).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await ReportAsync(recording, written, LocalRecordingState.Failed, RecordingErrors.CaptureFailed + "|" + ex.Message).ConfigureAwait(false);
        }
        finally
        {
            _active.Remove(recording.ScheduleId);
            source.Dispose();
        }
    }

    private async Task ReportAsync(LocalRecording recording, long bytes, LocalRecordingState state, string? error)
    {
        var updated = recording with
        {
            Bytes = bytes,
            State = state,
            Error = error,
            UpdatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        await _store.UpdateAsync(updated).ConfigureAwait(false);
        Changed?.Invoke(this, updated);
    }
}
