using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using OwnTV.Application.Ports;
using OwnTV.Core.Playback;
using OwnTV.Core.Ports;
using OwnTV.Player.Mpv.Native;

namespace OwnTV.Player.Mpv;

/// <summary>
/// An audio track exposed by the current stream. <see cref="Lang"/>/<see cref="Codec"/> are
/// the stable identity a remembered choice is stored by; <see cref="Id"/> is this load's
/// engine id and is never persisted.
/// </summary>
public sealed record AudioTrackInfo(
    string Id,
    string Label,
    string? Lang = null,
    string? Codec = null,
    bool Selected = false);

/// <summary>
/// M0 spike implementation: creates libmpv, binds it to the HWND supplied by the WPF host,
/// and translates observed properties into <see cref="PlaybackState"/> notifications.
/// </summary>
public sealed class MpvPlayer : IPlaybackService, IDisposable
{
    private readonly PlaybackStateObservable _states = new();
    private readonly object _gate = new();
    private readonly IPlaybackDiagnostics _diagnostics;
    private MpvHandle? _handle;
    private CancellationTokenSource? _events;
    private Task? _eventTask;
    private nint _hostHandle;
    private bool _initialized;
    private bool _disposed;

    private TimeSpan _position;
    private TimeSpan _duration;
    private bool _paused;
    private int _width;
    private int _height;
    private bool _hasFile;
    private bool _isLive;
    private bool _isArchive;
    private bool _endReached;
    private bool _buffering;
    private bool _seeking;
    private bool _everPlayed;
    private double _lastPositionSeconds = -1;
    private long _lastProgressTicks;
    private long? _stallSinceTicks;
    private long _lastStallCheckTicks;
    private long _stallThresholdMs = StallDetectionPolicy.DefaultThresholdMs;
    private int _pendingStopCredits;
    private string? _error;
    private string? _lastBufferLog;
    private string? _bufferInfo;
    private long _lastPositionPublishTicks;
    private PlayerSettings _settings = PlayerSettings.Default;
    private PlaybackRequest? _request;
    private int _openGeneration;
    private MpvStartRung _startRung = MpvStartRung.Default;
    private double _speed = PlaybackSpeed.Default;
    private IReadOnlyList<SkipSegment> _skipSegments = Array.Empty<SkipSegment>();
    private long _lastSkippedStartMs = -1;
    private StreamInfo _streamInfo = MpvStreamInfo.Empty;
    private long _lastStreamInfoRefreshTicks;

    // --- Start-failure ladder (16.2, Core StartFailureLadder + OwnTVPlayer rungs) -------------
    // Item state lives across the silent retries of one Open (Core ItemState: reset only on a
    // genuinely new item, never on a ladder reload). All fields below are under _gate.
    private static readonly Regex HttpErrorRx = new(@"HTTP error (\d{3})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HttpStatusRx = new(@"HTTP/1\.\d (\d{3})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private readonly IProviderLessonStore? _lessons;
    private Task? _lessonsLoadTask;
    private readonly Dictionary<string, long> _uaLessonLearnedAtMs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _uaBlockingHosts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _tolerantUrls = new(StringComparer.Ordinal);
    private readonly List<string> _tolerantUrlOrder = [];
    private int? _lastHttpStatus;
    private string? _lastMpvErrorText;
    private string? _itemCurrentUrl;
    private string? _itemAltBaseUrl;
    private int _itemAutoRetries;
    private bool _itemTriedAltFormat;
    private bool _itemTriedCatchupPhp;
    private bool _itemTriedTolerantDemux;
    private bool _itemTriedSoftwareDecoder;
    private bool _itemTriedUaRetry;
    private bool _itemTriedReducedBuffers;
    private bool _itemUaExplicit;
    private bool _learnUaOnLoaded;
    // Remembered-track apply halves (Core TrackRecall): each closes once its track list
    // has been seen, or when the user picks a track manually (a late apply must not undo it).
    private bool _trackAudioApplied;
    private bool _trackSubApplied;
    private int _ladderSeq;
    private long _ladderFallbackDelayMs = StartFailurePlanner.FallbackDelayMs;
    private long _ladderBackoffBaseMs = 1000;

    public MpvPlayer(IPlaybackDiagnostics? diagnostics = null, IProviderLessonStore? lessons = null)
    {
        _diagnostics = diagnostics ?? NullPlaybackDiagnostics.Instance;
        _lessons = lessons;
    }

    public PlaybackCapabilities Capabilities { get; } = new();

    public nint HostHandle
    {
        get => _hostHandle;
        set => _hostHandle = value;
    }

    public IObservable<PlaybackState> State => _states;

    public Task ApplySettingsAsync(PlayerSettings settings, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(settings);
        return Task.Run(() =>
        {
            lock (_gate)
            {
                _settings = settings;
                if (!_initialized)
                {
                    return;
                }

                ApplyStartupSettings();
                ApplyRuntimeSettings();
            }
        }, ct);
    }

    public async Task OpenAsync(PlaybackRequest request, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        var drm = DrmPolicy.Parse(request.DrmScheme);
        if (DrmPolicy.IsUnsupported(drm))
        {
            // Never fall back to an unprotected URL. mpv has no DRM path, so the only safe
            // outcome is an explicit refusal with a code the UI can localise. Any stream that
            // was playing is stopped so the refusal never leaves unprotected video on screen.
            var stopCurrent = false;
            lock (_gate)
            {
                stopCurrent = _initialized && _hasFile;
                _openGeneration++;
                _request = null;
                _startRung = MpvStartRung.Default;
                _hasFile = false;
                _isArchive = false;
                _endReached = false;
                ResetStallTrackingLocked();
                _error = DrmPolicy.UnsupportedErrorCode;
                _pendingStopCredits = stopCurrent ? 1 : 0;
                ResetStreamInfoLocked();
            }

            if (stopCurrent)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        Command("stop");
                    }
                    catch (Exception ex)
                    {
                        _diagnostics.Error("drm/stop", ex);
                    }
                }, CancellationToken.None);
            }

            _diagnostics.Event("drm/refused", DrmPolicy.Name(drm));
            PublishState();
            return;
        }

        // Persisted provider lessons must be in before the first load picks its User-Agent
        // (Core awaitPersisted holds a tune the same way). A load failure never blocks playback.
        await EnsureLessonsLoadedAsync().ConfigureAwait(false);

        _diagnostics.Event("open/begin", request.StartPositionSeconds is { } start
            ? $"start={start.ToString(CultureInfo.InvariantCulture)}"
            : "start=none");

        int generation;
        lock (_gate)
        {
            generation = ++_openGeneration;
        }

        await Task.Run(() =>
        {
            // Initialization runs off the UI thread: the event loop must never hold _gate
            // while a dispatcher callback waits for the UI thread to become available.
            lock (_gate)
            {
                _request = request;
                _startRung = MpvStartRung.Default;
                // New item: the ladder's per-item state resets here and only here; ladder
                // reloads of this same item keep what they have already tried.
                _ladderSeq++;
                _itemCurrentUrl = request.Url;
                _itemAltBaseUrl = request.Url;
                _itemAutoRetries = 0;
                _itemTriedAltFormat = false;
                _itemTriedCatchupPhp = false;
                _itemTriedTolerantDemux = _tolerantUrls.Contains(request.Url);
                if (_itemTriedTolerantDemux)
                {
                    _startRung = MpvStartRung.TolerantDemux;
                }

                _itemTriedSoftwareDecoder = false;
                _itemTriedUaRetry = false;
                _itemTriedReducedBuffers = false;
                _learnUaOnLoaded = false;
                _trackAudioApplied = false;
                _trackSubApplied = false;
                _lastHttpStatus = null;
                _lastMpvErrorText = null;
                _speed = PlaybackSpeed.Clamp(request.Speed ?? _settings.Speed);
                _lastSkippedStartMs = -1;
                ResetStreamInfoLocked();
                if (!_initialized)
                {
                    EnsureCreated();
                    SetOption("wid", _hostHandle.ToString(CultureInfo.InvariantCulture));
                    SetOption("vo", "gpu");
                    SetOption("gpu-context", "d3d11");
                    SetOption("hwdec", "auto-safe");
                    SetOption("force-window", "yes");
                    SetOption("idle", "yes");
                    // The WPF overlay owns all interaction; mpv must not act on raw input that
                    // reaches the video HWND while the overlay is hidden (MBTN_LEFT pauses by default).
                    SetOption("input-default-bindings", "no");
                    SetOption("input-vo-keyboard", "no");
                    ApplyStartupSettings();

                    Check(MpvNative.Initialize(_handle!.DangerousGetHandle()), "mpv_initialize");
                    _initialized = true;
                    ObserveProperties();
                    StartEventLoop();
                }
                else
                {
                    SetProperty("wid", _hostHandle.ToString(CultureInfo.InvariantCulture));
                    ApplyStartupSettings();
                }

                ApplyLadderOptions();
                // Per-item headers: the item's own User-Agent wins over the source/request one, and
                // the remaining headers are written on every load so a plain item clears the last
                // item's. A Referer carried in the headers travels in http-header-fields, so the
                // referrer option is cleared in that case rather than sent twice.
                var headers = StreamHeaders.Decode(request.HttpHeaders);
                var headerReferer = StreamHeaders.RefererOf(headers);
                var headerUserAgent = StreamHeaders.UserAgentOf(headers);
                // An explicitly configured User-Agent (per-item header or source) is the user's
                // decision and is never second-guessed by a learned lesson (Core contract).
                _itemUaExplicit = headerUserAgent is not null
                    || !string.IsNullOrWhiteSpace(request.UserAgent);
                var hostBlocksDefaultUa = !_itemUaExplicit
                    && _uaBlockingHosts.Contains(StartFailurePlanner.HostKey(request.Url));
                SetOption("user-agent", headerUserAgent
                    ?? (!string.IsNullOrWhiteSpace(request.UserAgent) ? request.UserAgent
                        : hostBlocksDefaultUa ? StartFailurePlanner.FallbackUserAgent
                        : "OwnTV/1.0"));
                SetOption("referrer", headerReferer is not null ? string.Empty : request.Referer ?? string.Empty);
                SetOption("http-header-fields", StreamHeaders.ToMpvHeaderFields(headers));
                SetOption("stream-lavf-o", MpvStreamOptions.StreamLavfOptionsFor(
                    request.Url, request.IsLive, MpvStreamOptions.IsHlsUrl(request.Url)));
                SetOption("network-timeout", MpvStreamOptions.NetworkTimeoutSecs(request.IsLive)
                    .ToString(CultureInfo.InvariantCulture));
                if (!string.IsNullOrWhiteSpace(request.HttpProxy))
                {
                    SetOption("http-proxy", request.HttpProxy);
                }
                else
                {
                    TrySetOption("http-proxy", "");
                }

                // A live feed must not park on its last frame; the app handles the EOF instead.
                _isLive = request.IsLive;
                _isArchive = request.IsArchive;
                SetOption("keep-open", request.IsLive ? "no" : "yes");
                // Replacing a playing file makes mpv emit STOP. Credit it so it never looks like EOF.
                _pendingStopCredits = _hasFile ? 1 : 0;

                _hasFile = true;
                _endReached = false;
                ResetStallTrackingLocked();
                _error = null;
                _position = TimeSpan.Zero;
                _duration = TimeSpan.Zero;
                _width = 0;
                _height = 0;
                _paused = false;
                _lastPositionPublishTicks = 0;
                SetProperty("pause", "no");
                ApplyRuntimeSettings();
                RefreshStreamInfoLocked();
            }

            // A newer Open/Stop superseded this load while it was queued: never load a stale
            // request. The generation re-check and the loadfile are atomic under _gate —
            // Stop/Open bump the generation under the same lock, so a stop can no longer
            // slip between the check and the load and leave the file playing after it.
            bool superseded;
            lock (_gate)
            {
                superseded = generation != _openGeneration || ct.IsCancellationRequested;
                if (superseded)
                {
                    // Undo this load's optimistic _hasFile (set in the lock block above):
                    // nothing was ever loaded into mpv, so no EndFile will ever clear it
                    // and observers would see "playing" forever. Only when no newer load
                    // owns the state now (_request null after a Stop, or still ours before
                    // the superseding Open's own lock block runs and re-sets it).
                    if (_request is null || ReferenceEquals(_request, request))
                    {
                        _hasFile = false;
                        _stallSinceTicks = null;
                    }
                }
                else
                {
                    LoadCurrent(request);
                }
            }

            if (superseded)
            {
                _diagnostics.Event("open/superseded");
                PublishState();
                return;
            }

            _diagnostics.Event("open/loaded", "rung=" + MpvStartLadder.Label(_startRung));
            PublishState();
        }, ct);
    }

    public Task StopAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() =>
        {
            // Generation bump, state clear and the stop command are atomic under _gate:
            // a loadfile from a racing Open either happens strictly before (and is then
            // stopped, its EndFile credited below) or strictly after the bump (and its
            // re-check rejects it). Clearing _hasFile here also converges the state when
            // mpv swallows a stop issued mid-open without ever emitting EndFile.
            lock (_gate)
            {
                _openGeneration++;
                _ladderSeq++;
                _learnUaOnLoaded = false;
                _request = null;
                _stallSinceTicks = null;
                if (_hasFile && _pendingStopCredits < 4)
                {
                    _pendingStopCredits++;
                }

                _hasFile = false;
                Command("stop");
            }

            PublishState();
        }, ct);
    }

    public Task SetPausedAsync(bool paused, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() => SetProperty("pause", paused ? "yes" : "no"), ct);
    }

    /// <summary>
    /// Whether mpv seek is allowed for this load: live-edge playback is not seekable, but a
    /// catch-up/timeshift archive (still flagged live for buffering) is a finite programme and is.
    /// </summary>
    public static bool SeekAllowed(bool isLive, bool isArchive) => !isLive || isArchive;

    public Task SeekAsync(long seconds, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() =>
        {
            // Guard and command are atomic under _gate: a content change (Open/Stop bump
            // the generation and swap _isLive/_isArchive under the same lock) can no
            // longer land a seek meant for the old load on the new one.
            lock (_gate)
            {
                if (_disposed || !_initialized || !SeekAllowed(_isLive, _isArchive))
                {
                    return;
                }

                Check(Command("seek", seconds.ToString(CultureInfo.InvariantCulture), "relative"), "seek");
            }
        }, ct);
    }

    public Task SeekToAsync(long seconds, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var target = Math.Max(0, seconds).ToString(CultureInfo.InvariantCulture);
        return Task.Run(() =>
        {
            lock (_gate)
            {
                if (_disposed || !_initialized || !SeekAllowed(_isLive, _isArchive))
                {
                    return;
                }

                Check(Command("seek", target, "absolute"), "seek");
            }
        }, ct);
    }

    public Task SetVolumeAsync(double volume, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var value = Math.Clamp(volume, 0, 200).ToString("0.##", CultureInfo.InvariantCulture);
        return Task.Run(() => SetProperty("volume", value), ct);
    }

    /// <summary>Sets the mpv playback rate. The value is clamped and kept in <see cref="PlayerSettings"/>.</summary>
    public Task SetSpeedAsync(double rate, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var value = PlaybackSpeed.Clamp(rate);
        return Task.Run(() =>
        {
            lock (_gate)
            {
                _speed = value;
                _settings = _settings with { Speed = value };
                TrySetProperty("speed", value.ToString("0.##", CultureInfo.InvariantCulture));
            }

            PublishState();
        }, ct);
    }

    /// <summary>Installs read-only skip segments for the current item; an empty list clears them.</summary>
    public Task SetSkipSegmentsAsync(IReadOnlyList<SkipSegment> segments, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var copy = segments?.ToArray() ?? Array.Empty<SkipSegment>();
        return Task.Run(() =>
        {
            lock (_gate)
            {
                _skipSegments = copy;
                _lastSkippedStartMs = -1;
            }
        }, ct);
    }

    /// <summary>Applies mpv's sub-delay in seconds; positive values show cues later.</summary>
    public Task SetSubtitleDelayAsync(int milliseconds, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var seconds = Math.Clamp(milliseconds, -600_000, 600_000) / 1000d;
        return Task.Run(
            () => TrySetProperty("sub-delay", seconds.ToString("0.###", CultureInfo.InvariantCulture)),
            ct);
    }

    public Task SetSubtitleTrackAsync(string id, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_gate)
        {
            _trackSubApplied = true;
        }

        return Task.Run(() => TrySetProperty("sid", string.IsNullOrWhiteSpace(id) ? "auto" : id), ct);
    }

    public Task SetMutedAsync(bool muted, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() => SetProperty("mute", muted ? "yes" : "no"), ct);
    }

    public Task SetSubtitlesAsync(bool visible, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() => TrySetProperty("sub-visibility", visible ? "yes" : "no"), ct);
    }

    public Task SetAudioTrackAsync(string id, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_gate)
        {
            _trackAudioApplied = true;
        }

        return Task.Run(() => TrySetProperty("aid", id), ct);
    }

    /// <summary>Applies a framing mode; unsupported mpv options are ignored per property.</summary>
    public Task SetAspectAsync(string mode, double zoom, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() =>
        {
            lock (_gate)
            {
                ApplyAspect(mode, zoom);
            }
        }, ct);
    }

    public Task<IReadOnlyList<AudioTrackInfo>> GetAudioTracksAsync(CancellationToken ct) =>
        Task.Run(() =>
        {
            var tracks = ReadTrackDescriptors("audio");
            IReadOnlyList<AudioTrackInfo> result = tracks
                .Select(t => new AudioTrackInfo(t.Id, TrackLabel(t), t.Lang, t.Codec, t.Selected))
                .ToList();
            return result;
        }, ct);

    public Task<IReadOnlyList<SubtitleTrackInfoPort>> GetSubtitleTracksAsync(CancellationToken ct) =>
        Task.Run(() =>
        {
            var tracks = ReadTrackDescriptors("sub");
            IReadOnlyList<SubtitleTrackInfoPort> result = tracks
                .Select(t => new SubtitleTrackInfoPort(t.Id, TrackLabel(t), t.Lang, t.Codec, t.Selected, t.IsImage))
                .ToList();
            return result;
        }, ct);

    private static string TrackLabel(TrackDescriptor track) =>
        !string.IsNullOrWhiteSpace(track.Title) ? track.Title!
        : !string.IsNullOrWhiteSpace(track.Lang) ? track.Lang!
        : $"{TTrack} {track.Id}";

    /// <summary>Reads mpv's <c>track-list</c> JSON into descriptors (language/codec/selected),
    /// the identity the remembered-choice policy matches on. Empty on any failure.</summary>
    private List<TrackDescriptor> ReadTrackDescriptors(string type)
    {
        if (!_initialized || _handle is null || _handle.IsClosed)
        {
            return [];
        }

        var pointer = MpvNative.GetPropertyString(_handle.DangerousGetHandle(), "track-list");
        if (pointer == IntPtr.Zero)
        {
            return [];
        }

        try
        {
            var json = Marshal.PtrToStringUTF8(pointer);
            return string.IsNullOrWhiteSpace(json) ? [] : ParseTrackDescriptors(json, type);
        }
        catch (JsonException)
        {
            return [];
        }
        finally
        {
            MpvNative.Free(pointer);
        }
    }

    private static List<TrackDescriptor> ParseTrackDescriptors(string json, string type)
    {
        using var document = JsonDocument.Parse(json);
        var tracks = new List<TrackDescriptor>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            if (!element.TryGetProperty("type", out var elementType) || elementType.GetString() != type)
            {
                continue;
            }

            var id = element.TryGetProperty("id", out var idValue)
                ? idValue.GetInt64().ToString(CultureInfo.InvariantCulture)
                : "1";
            tracks.Add(new TrackDescriptor(
                Id: id,
                Lang: element.TryGetProperty("lang", out var lang) ? lang.GetString() : null,
                Codec: element.TryGetProperty("codec", out var codec) ? codec.GetString() : null,
                Title: element.TryGetProperty("title", out var title) ? title.GetString() : null,
                Selected: element.TryGetProperty("selected", out var selected) && selected.GetBoolean(),
                IsImage: element.TryGetProperty("image", out var image) && image.GetBoolean()));
        }

        return tracks;
    }

    private const string TTrack = "Track";

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _diagnostics.Event("dispose/begin");
        _events?.Cancel();
        try
        {
            if (_initialized && _handle is { IsInvalid: false })
            {
                Command("quit");
            }

            if (_eventTask is { } eventTask && !eventTask.Wait(TimeSpan.FromSeconds(2)))
            {
                _diagnostics.Event("dispose/event-loop-timeout");
            }
        }
        catch (Exception ex)
        {
            _diagnostics.Error("dispose", ex);
            // Teardown must never throw from Dispose.
        }
        finally
        {
            _events?.Dispose();
            _handle?.Dispose();
        }
    }

    private void ApplyStartupSettings()
    {
        var settings = _settings;
        TrySetOption("tone-mapping", settings.PreferSdr ? "hable" : "auto");
        TrySetOption("hdr-compute-peak", settings.PreferSdr ? "no" : "yes");
        TrySetOption("fps", settings.Fps > 0
            ? settings.Fps.ToString(CultureInfo.InvariantCulture)
            : "0");
        TrySetOption("audio-spdif", settings.Passthrough ? "ac3,dts,eac3,truehd,dts-hd" : "");
        TrySetOption("volume-max", settings.VolumeBoost ? "200" : "130");
        // A previous ladder rung must not leak into a new stream.
        TrySetOption("hwdec", "auto-safe");
        TrySetOption("demuxer-lavf-o", "");
        TrySetOption("cache-pause-wait", "0");

        ApplyBufferSettings(settings);
    }

    private void ApplyLadderOptions()
    {
        foreach (var (name, value) in MpvStartLadder.OptionsFor(_startRung))
        {
            TrySetOption(name, value);
        }
    }

    private static string LatencyBuffer(PlayerSettings settings) => settings.LatencyProfile switch
    {
        "high" => "4",
        "medium" => "1.5",
        _ => "0.2",
    };

    private void ApplyBufferSettings(PlayerSettings settings)
    {
        if (_isLive)
        {
            var live = LiveBufferPolicy.Resolve(settings.LiveLatency, settings.LiveCustomSecs, settings.LivePrerollSecs);
            var preroll = LiveBufferPolicy.ClampPreroll(settings.LivePrerollSecs);
            var bufferLog = $"{settings.LiveLatency}|{live.Readahead}|{live.Cache}|{preroll}";
            if (!string.Equals(bufferLog, _lastBufferLog, StringComparison.Ordinal))
            {
                _lastBufferLog = bufferLog;
                _diagnostics.Event("buffer/live",
                    $"mode={settings.LiveLatency} readahead={live.Readahead} cache={live.Cache} preroll={preroll}");
            }

            _bufferInfo = $"{settings.LiveLatency} · {live.Readahead}/{live.Cache}s";
            TrySetOption("cache", "yes");
            TrySetOption("cache-secs", live.Cache.ToString(CultureInfo.InvariantCulture));
            TrySetOption("demuxer-readahead-secs", live.Readahead.ToString(CultureInfo.InvariantCulture));
            TrySetOption("cache-pause-initial", preroll > 0 ? "yes" : "no");
            if (preroll > 0)
            {
                TrySetOption("cache-pause-wait", preroll.ToString(CultureInfo.InvariantCulture));
            }

            return;
        }

        var buffer = LatencyBuffer(settings);
        _bufferInfo = $"{settings.LatencyProfile} · {buffer}s";
        TrySetOption("cache", settings.LatencyProfile == "low" ? "no" : "yes");
        TrySetOption("cache-secs", buffer);
        TrySetOption("demuxer-readahead-secs", buffer);
        TrySetOption("cache-pause-initial", "no");
    }

    private void ApplyRuntimeSettings()
    {
        var settings = _settings;
        ApplyAspect(settings.Aspect, (settings.ZoomPercent - 100) / 100d);
        TrySetProperty("brightness", ((settings.BrightnessPercent - 50) * 2).ToString(CultureInfo.InvariantCulture));
        TrySetProperty("aid", MapTrack(settings.AudioTrack));
        TrySetProperty("sid", MapTrack(settings.SubtitleTrack));
        ApplySubtitleStyle(settings);
        TrySetProperty("volume", Math.Clamp(settings.Volume, 0, settings.VolumeBoost ? 200 : 130)
            .ToString("0.##", CultureInfo.InvariantCulture));
        TrySetProperty("speed", _speed.ToString("0.##", CultureInfo.InvariantCulture));

        ApplyBufferSettings(settings);
    }

    private void ApplySubtitleStyle(PlayerSettings settings)
    {
        var anchor = SubtitleStyle.NormaliseAnchor(settings.SubtitlePositionAnchor);
        var position = anchor == SubtitleStyle.AnchorDefault
            ? settings.SubtitlePosition
            : SubtitleStyle.MpvSubPos(anchor);
        TrySetProperty("sub-scale", SubtitleStyle.MpvScale(settings.SubtitleSizePercent)
            .ToString("0.##", CultureInfo.InvariantCulture));
        TrySetProperty("sub-font", string.IsNullOrWhiteSpace(settings.SubtitleFont)
            ? "sans-serif"
            : settings.SubtitleFont);
        TrySetProperty("sub-color", SubtitleStyle.MpvColor(settings.SubtitleColor));
        TrySetProperty("sub-pos", position.ToString(CultureInfo.InvariantCulture));
        TrySetProperty("sub-align-x", SubtitleStyle.MpvAlignX(anchor));
        if (SubtitleStyle.ClampOpacity(settings.SubtitleOpacityPercent) >= SubtitleStyle.OpacityMin)
        {
            TrySetProperty("sub-back-color", SubtitleStyle.MpvBackColor(settings.SubtitleOpacityPercent));
        }
    }

    private static string MapTrack(string value) => value switch
    {
        "off" or "no" => "no",
        "auto" or "" => "auto",
        "pt" or "por" => "por",
        "en" or "eng" => "eng",
        _ => value,
    };

    private void ApplyAspect(string mode, double zoom)
    {
        var zoomText = zoom.ToString("0.###", CultureInfo.InvariantCulture);
        switch (mode)
        {
            case "fill":
                TrySetProperty("video-unscaled", "no");
                TrySetProperty("keepaspect", "yes");
                TrySetProperty("video-aspect-override", "no");
                TrySetProperty("video-zoom", zoomText);
                break;
            case "stretch":
                TrySetProperty("video-unscaled", "no");
                TrySetProperty("keepaspect", "no");
                TrySetProperty("video-aspect-override", "no");
                TrySetProperty("video-zoom", "0");
                break;
            case "original":
                TrySetProperty("video-zoom", "0");
                TrySetProperty("video-aspect-override", "no");
                TrySetProperty("keepaspect", "yes");
                TrySetProperty("video-unscaled", "yes");
                break;
            case "16:9":
            case "4:3":
                TrySetProperty("video-unscaled", "no");
                TrySetProperty("keepaspect", "yes");
                TrySetProperty("video-zoom", "0");
                TrySetProperty("video-aspect-override", mode);
                break;
            default:
                TrySetProperty("video-unscaled", "no");
                TrySetProperty("keepaspect", "yes");
                TrySetProperty("video-zoom", zoomText);
                TrySetProperty("video-aspect-override", "no");
                break;
        }
    }

    private void EnsureCreated()
    {
        if (_handle is not null)
        {
            return;
        }

        var handle = MpvNative.Create();
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            throw new MpvUnavailableException();
        }

        var safe = new MpvHandle();
        safe.Assign(handle);
        _handle = safe;
    }

    /// <summary>Loads the current URL without changing headers, buffers or ladder options.</summary>
    private void LoadCurrent(PlaybackRequest request)
    {
        var result = request.StartPositionSeconds is > 0
            ? Command(
                "loadfile", request.Url, "replace", "-1",
                "start=" + request.StartPositionSeconds.Value.ToString(CultureInfo.InvariantCulture))
            : Command("loadfile", request.Url, "replace");
        Check(result, "loadfile");
    }

    private void ObserveProperties()
    {
        var handle = _handle!.DangerousGetHandle();
        Check(MpvNative.ObserveProperty(handle, 1, "time-pos", (int)MpvFormat.Double), "observe time-pos");
        Check(MpvNative.ObserveProperty(handle, 2, "duration", (int)MpvFormat.Double), "observe duration");
        Check(MpvNative.ObserveProperty(handle, 3, "pause", (int)MpvFormat.Flag), "observe pause");
        Check(MpvNative.ObserveProperty(handle, 4, "video-params/w", (int)MpvFormat.Int64), "observe video width");
        Check(MpvNative.ObserveProperty(handle, 5, "video-params/h", (int)MpvFormat.Int64), "observe video height");
        Check(MpvNative.ObserveProperty(handle, 6, "path", (int)MpvFormat.String), "observe path");
        Check(MpvNative.ObserveProperty(handle, 7, "eof-reached", (int)MpvFormat.Flag), "observe eof-reached");
        Check(MpvNative.ObserveProperty(handle, 8, "core-idle", (int)MpvFormat.Flag), "observe core-idle");
        Check(MpvNative.ObserveProperty(handle, 9, "speed", (int)MpvFormat.Double), "observe speed");
        // Buffering/seek flags gate the stall watchdog; probed to exist on this libmpv build,
        // but observed tolerantly so a build without them degrades to position-only tracking.
        TryObserveProperty(handle, 10, "paused-for-cache");
        TryObserveProperty(handle, 11, "seeking");
        // Warn+ log lines carry the HTTP status ("HTTP error 403 …") the start-failure
        // ladder classifies repeat requests by (Core lastMpvError). Optional: a build
        // without log messages simply never classifies a refusal.
        var logResult = MpvNative.RequestLogMessages(handle, "warn");
        if (logResult < 0)
        {
            _diagnostics.Error("mpv-observe", new InvalidOperationException($"request log messages: {MpvNative.DescribeError(logResult)}"));
        }
    }

    private void TryObserveProperty(nint handle, ulong id, string name)
    {
        var result = MpvNative.ObserveProperty(handle, id, name, (int)MpvFormat.Flag);
        if (result < 0)
        {
            _diagnostics.Error("mpv-observe", new InvalidOperationException($"observe {name}: {MpvNative.DescribeError(result)}"));
        }
    }

    /// <summary>Captures the HTTP status from an mpv log line for the running attempt
    /// (Core classified repeats by the same last-error text). Log strings are only valid
    /// until the next event, so they are copied here.</summary>
    private void OnLogMessage(IntPtr data)
    {
        if (data == IntPtr.Zero)
        {
            return;
        }

        var message = Marshal.PtrToStructure<MpvLogMessage>(data);
        var text = message.Text == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(message.Text);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var match = HttpErrorRx.Match(text);
        if (!match.Success)
        {
            match = HttpStatusRx.Match(text);
        }

        if (!match.Success
            || !int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var status))
        {
            return;
        }

        lock (_gate)
        {
            _lastHttpStatus = status;
            _lastMpvErrorText = text.Trim();
        }

        _diagnostics.Event("ladder/http-status", status.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Session memory of URLs that needed tolerant demuxing (Core
    /// <c>tolerantDemuxStreams</c>): future opens of the same URL start on that rung.</summary>
    private void RememberTolerantUrlLocked(string url)
    {
        if (!_tolerantUrls.Add(url))
        {
            return;
        }

        _tolerantUrlOrder.Add(url);
        if (_tolerantUrlOrder.Count > 512)
        {
            _tolerantUrls.Remove(_tolerantUrlOrder[0]);
            _tolerantUrlOrder.RemoveAt(0);
        }
    }

    /// <summary>Records that <paramref name="url"/>'s host refuses the default User-Agent
    /// (caller holds <see cref="_gate"/>). The caller persists the lesson after the lock.</summary>
    private void LearnBlockedUaLocked(string url)
    {
        var host = StartFailurePlanner.HostKey(url);
        if (host.Length == 0)
        {
            return;
        }

        _uaLessonLearnedAtMs[host] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _uaBlockingHosts.Add(host);
        _diagnostics.Event("ladder/lesson/blocked-ua", host);
    }

    /// <summary>Loads persisted lessons once (Core <c>awaitPersisted</c>). Failures degrade
    /// to session-only lessons; expired/malformed entries self-heal in the codec.</summary>
    private Task EnsureLessonsLoadedAsync()
    {
        lock (_gate)
        {
            _lessonsLoadTask ??= LoadLessonsAsync();
            return _lessonsLoadTask;
        }
    }

    private async Task LoadLessonsAsync()
    {
        if (_lessons is null)
        {
            return;
        }

        try
        {
            var text = await _lessons.LoadAsync(CancellationToken.None).ConfigureAwait(false);
            var decoded = ProviderLessonCodec.Decode(text, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            lock (_gate)
            {
                foreach (var (host, at) in decoded)
                {
                    _uaLessonLearnedAtMs.TryAdd(host, at);
                    _uaBlockingHosts.Add(host);
                }
            }

            if (decoded.Count > 0)
            {
                _diagnostics.Event("ladder/lessons-loaded", decoded.Count.ToString(CultureInfo.InvariantCulture));
            }
        }
        catch (Exception ex)
        {
            _diagnostics.Error("ladder/lessons-load", ex);
        }
    }

    private async Task SaveLessonsAsync()
    {
        if (_lessons is null)
        {
            return;
        }

        string text;
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var host in _uaLessonLearnedAtMs
                         .Where(kv => !ProviderLessonCodec.IsValid(kv.Value, now))
                         .Select(kv => kv.Key).ToList())
            {
                _uaLessonLearnedAtMs.Remove(host);
                _uaBlockingHosts.Remove(host);
            }

            text = ProviderLessonCodec.Encode(_uaLessonLearnedAtMs);
        }

        try
        {
            await _lessons.SaveAsync(text, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _diagnostics.Error("ladder/lessons-save", ex);
        }
    }

    /// <summary>
    /// Applies the remembered audio/subtitle languages carried by the load's request once
    /// the track list is known (Core <c>TrackRecall.apply</c>): each half closes when its
    /// track list is first seen, a missing preferred language changes nothing (the global
    /// default stands and the stored preference is kept), and a manual pick closes its half.
    /// Windows mpv draws bitmap subtitles on its gpu path, so image tracks are allowed here
    /// (unlike Core's mpv-live restriction).
    /// </summary>
    private void TryApplyRememberedTracks()
    {
        PlaybackRequest? request;
        lock (_gate)
        {
            request = _request;
            if (request is null || (_trackAudioApplied && _trackSubApplied)
                || (request.PreferredAudioLang is null && request.PreferredSubtitleLang is null))
            {
                return;
            }
        }

        var audioTracks = ReadTrackDescriptors("audio");
        var subTracks = ReadTrackDescriptors("sub");
        string? audioPickId = null;
        string? subPickId = null;
        var subOff = false;
        lock (_gate)
        {
            if (_request != request || _disposed)
            {
                return;
            }

            if (!_trackAudioApplied && audioTracks.Count > 0)
            {
                _trackAudioApplied = true;
                audioPickId = TrackMemoryPolicy.AudioToSelect(audioTracks, request.PreferredAudioLang)?.Id;
            }

            if (!_trackSubApplied && subTracks.Count > 0)
            {
                _trackSubApplied = true;
                var action = TrackMemoryPolicy.SubtitleActionFor(
                    subTracks, request.PreferredSubtitleLang, allowImage: true);
                subOff = action.Kind == SubtitleTrackActionKind.Off;
                subPickId = action.Kind == SubtitleTrackActionKind.Select ? action.Track!.Id : null;
            }
        }

        if (audioPickId is not null)
        {
            TrySetProperty("aid", audioPickId);
            _diagnostics.Event("tracks/apply-audio", audioPickId);
        }

        if (subOff)
        {
            TrySetProperty("sid", "no");
            _diagnostics.Event("tracks/apply-subtitle-off");
        }
        else if (subPickId is not null)
        {
            TrySetProperty("sid", subPickId);
            _diagnostics.Event("tracks/apply-subtitle", subPickId);
        }
    }

    /// <summary>Per-load stall tracking reset (caller holds <see cref="_gate"/>).</summary>
    private void ResetStallTrackingLocked()
    {
        _buffering = false;
        _seeking = false;
        _everPlayed = false;
        _lastPositionSeconds = -1;
        _lastProgressTicks = Environment.TickCount64;
        _stallSinceTicks = null;
    }

    private void StartEventLoop()
    {
        _events = new CancellationTokenSource();
        var token = _events.Token;
        _eventTask = Task.Run(() => EventLoop(token), token);
    }

    private void EventLoop(CancellationToken token)
    {
        var owner = _handle!;
        var added = false;
        try
        {
            // Keep the SafeHandle alive until the loop exits; Dispose must not release
            // mpv while WaitEvent is still inside a native call.
            owner.DangerousAddRef(ref added);
            var handle = owner.DangerousGetHandle();
            var lastHeartbeat = Environment.TickCount64;
            _diagnostics.Event("event-loop/begin");
            while (!token.IsCancellationRequested)
            {
                if (Environment.TickCount64 - lastHeartbeat >= 30000)
                {
                    lastHeartbeat = Environment.TickCount64;
                    bool hasFile;
                    bool paused;
                    double position;
                    lock (_gate)
                    {
                        hasFile = _hasFile;
                        paused = _paused;
                        position = _position.TotalSeconds;
                        if (hasFile)
                        {
                            RefreshStreamInfoLocked();
                        }
                    }

                    _diagnostics.Event("event-loop/tick",
                        $"file={(hasFile ? 1 : 0)} paused={(paused ? 1 : 0)} " +
                        $"position={position.ToString("F1", CultureInfo.InvariantCulture)}");
                }

                // Stall watchdog: ~1 s cadence inside the existing event loop (no busy loop).
                // Detection is a pure predicate over the tracked snapshot; recovery stays with
                // the shell's existing reconnect seams, which own their budgets.
                if (Environment.TickCount64 - _lastStallCheckTicks >= 1000)
                {
                    _lastStallCheckTicks = Environment.TickCount64;
                    bool stallStarted;
                    long? stallSince;
                    lock (_gate)
                    {
                        var nowMs = Environment.TickCount64;
                        var stalled = StallDetectionPolicy.IsStalled(
                            _hasFile, _everPlayed, _paused, _seeking, _endReached,
                            _everPlayed ? _lastProgressTicks : null, nowMs, _stallThresholdMs);
                        stallStarted = stalled && _stallSinceTicks is null;
                        if (stallStarted)
                        {
                            _stallSinceTicks = _lastProgressTicks;
                        }

                        stallSince = _stallSinceTicks;
                    }

                    if (stallStarted)
                    {
                        _diagnostics.Event("stall/detected", $"since={stallSince}");
                        PublishState();
                    }
                }

                if (owner.IsInvalid || owner.IsClosed)
                {
                    _diagnostics.Event("event-loop/end", "handle-closed");
                    return;
                }

                var ptr = MpvNative.WaitEvent(handle, 0.1);
                if (ptr == IntPtr.Zero)
                {
                    continue;
                }

                var ev = Marshal.PtrToStructure<MpvEvent>(ptr);
                switch ((MpvEventId)ev.EventId)
                {
                    case MpvEventId.None:
                        break;
                    case MpvEventId.Shutdown:
                        _diagnostics.Event("event-loop/end", "mpv-shutdown");
                        return;
                    case MpvEventId.StartFile:
                        _diagnostics.Event("file/start");
                        break;
                    case MpvEventId.FileLoaded:
                        var learnUaLesson = false;
                        lock (_gate)
                        {
                            // A late FILE_LOADED cancels any pending start-failure retry
                            // (Core cancels its error-check job the same way).
                            _ladderSeq++;
                            if (_learnUaOnLoaded && _itemCurrentUrl is not null)
                            {
                                // The fallback identity is what opened this file: proof the
                                // panel blocklists the default UA. Learn it panel-wide.
                                LearnBlockedUaLocked(_itemCurrentUrl);
                                _learnUaOnLoaded = false;
                                learnUaLesson = true;
                            }

                            RefreshStreamInfoLocked();
                        }

                        if (learnUaLesson)
                        {
                            _ = SaveLessonsAsync();
                        }

                        TryApplyRememberedTracks();
                        _diagnostics.Event("file/loaded");
                        PublishState();
                        break;
                    case MpvEventId.LogMessage:
                        OnLogMessage(ev.Data);
                        break;
                    case MpvEventId.PlaybackRestart:
                        lock (_gate)
                        {
                            RefreshStreamInfoLocked();
                        }

                        TryApplyRememberedTracks();
                        _diagnostics.Event("file/playback-restart");
                        PublishState();
                        break;
                    case MpvEventId.PropertyChange:
                        OnPropertyChanged(ev.Data);
                        break;
                    case MpvEventId.EndFile:
                        var reason = ev.Data == IntPtr.Zero ? 0 : Marshal.ReadInt32(ev.Data, 0);
                        var error = ev.Data == IntPtr.Zero ? 0 : Marshal.ReadInt32(ev.Data, 4);
                        PlaybackRequest? retry = null;
                        string? retryUserAgent = null;
                        long retryDelayMs = 0;
                        var retrySeq = 0;
                        var retryGeneration = 0;
                        lock (_gate)
                        {
                            var ownStop = reason == MpvPlaybackError.ReasonStop && _pendingStopCredits > 0;
                            if (ownStop)
                            {
                                _pendingStopCredits--;
                            }

                            var mapped = reason == MpvPlaybackError.ReasonStop || ownStop
                                ? null
                                : MpvPlaybackError.FromEndFile(reason, error);

                            // Start-failure ladder (16.2): only a load that never played is a
                            // start failure. Once progress happened, EOF/error belongs to the
                            // shell's existing recovery seams (16.1 watchdog / PlayerView),
                            // and the stall watchdog cannot fire here (_everPlayed is false,
                            // so StalledSinceMs stays null throughout the ladder).
                            StartFailureDecision? decision = null;
                            PlaybackRequest? retryRequest = null;
                            var isStartFailure = mapped is not null
                                && reason != MpvPlaybackError.ReasonEof && !ownStop
                                && !_everPlayed && _request is not null && !_disposed;
                            if (isStartFailure && _request is { } current)
                            {
                                var effectiveLive = _isLive && !_isArchive;
                                var currentUrl = _itemCurrentUrl ?? current.Url;
                                var altUrl = StartFailurePlanner.AltFormatCandidate(
                                    effectiveLive, _isArchive, _itemAltBaseUrl, currentUrl,
                                    _itemAutoRetries, _itemTriedAltFormat, _lastHttpStatus);
                                var catchupUrl = StartFailurePlanner.CatchupPhpCandidate(
                                    effectiveLive, currentUrl, _itemTriedCatchupPhp);
                                var state = new StartFailureState(
                                    Live: effectiveLive,
                                    IsArchive: _isArchive,
                                    HasUrl: !string.IsNullOrEmpty(currentUrl),
                                    AutoRetries: _itemAutoRetries,
                                    MaxRetries: StartFailurePlanner.MaxRetriesFor(effectiveLive),
                                    TriedAltFormat: _itemTriedAltFormat,
                                    TriedCatchupPhp: _itemTriedCatchupPhp,
                                    TriedTolerantDemux: _itemTriedTolerantDemux,
                                    TriedSoftwareDecoder: _itemTriedSoftwareDecoder,
                                    TriedUaRetry: _itemTriedUaRetry,
                                    TriedReducedBuffers: _itemTriedReducedBuffers,
                                    LocalFailure: MpvStartLadder.IsLocalStartFailure(mapped),
                                    HttpStatus: _lastHttpStatus,
                                    UserAgentExplicit: _itemUaExplicit,
                                    HostBlocksDefaultUa: _uaBlockingHosts.Contains(
                                        StartFailurePlanner.HostKey(currentUrl)));
                                decision = StartFailurePlanner.Next(state, altUrl, catchupUrl);
                                if (decision is not null)
                                {
                                    _itemAutoRetries = decision.AutoRetriesAfter;
                                    switch (decision.Rung)
                                    {
                                        case StartFailureRung.AltFormat:
                                            _itemTriedAltFormat = true;
                                            _itemCurrentUrl = altUrl;
                                            retryRequest = current with { Url = altUrl! };
                                            break;
                                        case StartFailureRung.CatchupPhp:
                                            _itemTriedCatchupPhp = true;
                                            _itemCurrentUrl = catchupUrl;
                                            retryRequest = current with { Url = catchupUrl! };
                                            break;
                                        case StartFailureRung.AutoRetry:
                                            retryRequest = current with { Url = currentUrl };
                                            break;
                                        case StartFailureRung.TolerantDemux:
                                            _itemTriedTolerantDemux = true;
                                            _startRung = MpvStartRung.TolerantDemux;
                                            RememberTolerantUrlLocked(currentUrl);
                                            retryRequest = current with { Url = currentUrl };
                                            break;
                                        case StartFailureRung.SoftwareDecoder:
                                            _itemTriedSoftwareDecoder = true;
                                            _startRung = MpvStartRung.SoftwareDecoder;
                                            retryRequest = current with { Url = currentUrl };
                                            break;
                                        case StartFailureRung.UaRetry:
                                            _itemTriedUaRetry = true;
                                            _learnUaOnLoaded = true;
                                            retryUserAgent = StartFailurePlanner.FallbackUserAgent;
                                            retryRequest = current with { Url = currentUrl };
                                            break;
                                        case StartFailureRung.ReducedBuffers:
                                            _itemTriedReducedBuffers = true;
                                            _startRung = MpvStartRung.ReducedBuffers;
                                            retryRequest = current with { Url = currentUrl };
                                            break;
                                    }
                                }
                            }

                            if (decision is not null && retryRequest is not null)
                            {
                                _error = null;
                                _endReached = false;
                                _hasFile = true;
                                _lastSkippedStartMs = -1;
                                // This attempt's HTTP verdict is consumed; the next attempt
                                // is classified by its own log lines.
                                var consumedStatus = _lastHttpStatus;
                                _lastHttpStatus = null;
                                ResetStallTrackingLocked();
                                ResetStreamInfoLocked();
                                ApplyLadderOptions();
                                retry = retryRequest;
                                retrySeq = ++_ladderSeq;
                                retryGeneration = _openGeneration;
                                retryDelayMs = decision.Rung == StartFailureRung.AutoRetry
                                    ? _ladderBackoffBaseMs << Math.Clamp(decision.AutoRetriesAfter - 1, 0, 5)
                                    : _ladderFallbackDelayMs;
                                _diagnostics.Event("ladder/retry",
                                    $"rung={decision.Rung} mpv-rung={MpvStartLadder.Label(_startRung)} " +
                                    $"error={mapped} http={consumedStatus?.ToString(CultureInfo.InvariantCulture) ?? "none"} " +
                                    $"auto={_itemAutoRetries} delay={retryDelayMs}");
                            }
                            else
                            {
                                _hasFile = false;
                                _stallSinceTicks = null;
                                ResetStreamInfoLocked();
                                _endReached = reason == MpvPlaybackError.ReasonEof && !ownStop;
                                // A DRM refusal stops the previous stream; keep its error code
                                // instead of letting the credited STOP clear it.
                                _error = mapped ??
                                    (ownStop && _error == DrmPolicy.UnsupportedErrorCode
                                        ? DrmPolicy.UnsupportedErrorCode
                                        : null);
                            }

                            _diagnostics.Event("end-file",
                                $"reason={reason} error={error} ({MpvNative.DescribeError(error)}) " +
                                $"own-stop={(ownStop ? 1 : 0)} eof={(_endReached ? 1 : 0)} mapped={_error ?? "none"} " +
                                $"retry={(retry is null ? 0 : 1)}");
                        }

                        if (retry is not null)
                        {
                            var scheduledRetry = retry;
                            var scheduledUserAgent = retryUserAgent;
                            var scheduledSeq = retrySeq;
                            var scheduledGeneration = retryGeneration;
                            var scheduledDelay = retryDelayMs;
                            _ = Task.Run(async () =>
                            {
                                if (scheduledDelay > 0)
                                {
                                    await Task.Delay(TimeSpan.FromMilliseconds(scheduledDelay)).ConfigureAwait(false);
                                }

                                // Cancellation / superseded load / a late FILE_LOADED wins
                                // over the ladder: generation and sequence are re-checked
                                // after the delay, and the reload itself happens inside the
                                // same lock acquisition (Stop/Open bump the generation under
                                // _gate, so no stop can slip between check and loadfile).
                                lock (_gate)
                                {
                                    var stillCurrent = !_disposed
                                        && scheduledGeneration == _openGeneration
                                        && scheduledSeq == _ladderSeq
                                        && _request is not null;
                                    if (!stillCurrent)
                                    {
                                        return;
                                    }

                                    ApplyLadderOptions();
                                    if (scheduledUserAgent is not null)
                                    {
                                        TrySetProperty("user-agent", scheduledUserAgent);
                                    }

                                    try
                                    {
                                        LoadCurrent(scheduledRetry);
                                    }
                                    catch (Exception ex)
                                    {
                                        _diagnostics.Error("ladder/retry", ex);
                                    }
                                }
                            });
                        }

                        PublishState();
                        break;
                }
            }

            _diagnostics.Event("event-loop/end", "cancelled");
        }
        catch (Exception ex)
        {
            _diagnostics.Error("event-loop", ex);
        }
        finally
        {
            if (added)
            {
                owner.DangerousRelease();
            }
        }
    }

    private void OnPropertyChanged(IntPtr data)
    {
        if (data == IntPtr.Zero)
        {
            return;
        }

        var property = Marshal.PtrToStructure<MpvEventProperty>(data);
        var name = Marshal.PtrToStringUTF8(property.Name);
        if (name is null || property.Data == IntPtr.Zero)
        {
            return;
        }

        var publish = true;
        long? skipTo = null;
        var paused = false;
        lock (_gate)
        {
            switch (name)
            {
                case "time-pos" when property.Format == (int)MpvFormat.Double:
                    _position = TimeSpan.FromSeconds(Marshal.PtrToStructure<double>(property.Data));
                    var now = Environment.TickCount64;
                    var positionSeconds = _position.TotalSeconds;
                    if (_lastPositionSeconds < 0 || Math.Abs(positionSeconds - _lastPositionSeconds) > 0.01)
                    {
                        _lastPositionSeconds = positionSeconds;
                        _lastProgressTicks = now;
                        if (positionSeconds > 0)
                        {
                            _everPlayed = true;
                        }

                        _stallSinceTicks = null;
                    }
                    publish = now - _lastPositionPublishTicks >= 100;
                    if (publish)
                    {
                        _lastPositionPublishTicks = now;
                    }

                    paused = _paused;
                    var positionMs = (long)Math.Max(0, _position.TotalMilliseconds);
                    var segment = _skipSegments.FirstOrDefault(s =>
                        s.Kind is SkipKind.Intro or SkipKind.Recap &&
                        positionMs >= s.StartMs && positionMs < s.EndMs);
                    if (segment is not null && segment.StartMs != _lastSkippedStartMs)
                    {
                        skipTo = segment.EndMs;
                        _lastSkippedStartMs = segment.StartMs;
                    }
                    else if (_skipSegments.All(s => positionMs < s.StartMs || positionMs >= s.EndMs))
                    {
                        _lastSkippedStartMs = -1;
                    }

                    break;
                case "duration" when property.Format == (int)MpvFormat.Double:
                    _duration = TimeSpan.FromSeconds(Marshal.PtrToStructure<double>(property.Data));
                    break;
                case "pause" when property.Format == (int)MpvFormat.Flag:
                    _paused = Marshal.ReadInt32(property.Data) != 0;
                    if (_paused)
                    {
                        _stallSinceTicks = null;
                    }

                    _diagnostics.Event("property/pause", _paused ? "yes" : "no");
                    break;
                case "paused-for-cache" when property.Format == (int)MpvFormat.Flag:
                    _buffering = Marshal.ReadInt32(property.Data) != 0;
                    _diagnostics.Event("property/paused-for-cache", _buffering ? "yes" : "no");
                    break;
                case "seeking" when property.Format == (int)MpvFormat.Flag:
                    _seeking = Marshal.ReadInt32(property.Data) != 0;
                    _diagnostics.Event("property/seeking", _seeking ? "yes" : "no");
                    break;
                case "eof-reached" when property.Format == (int)MpvFormat.Flag:
                    _endReached = Marshal.ReadInt32(property.Data) != 0;
                    _diagnostics.Event("property/eof-reached", _endReached ? "yes" : "no");
                    break;
                case "core-idle" when property.Format == (int)MpvFormat.Flag:
                    _diagnostics.Event("property/core-idle",
                        Marshal.ReadInt32(property.Data) != 0 ? "yes" : "no");
                    break;
                case "video-params/w" when property.Format == (int)MpvFormat.Int64:
                    _width = (int)Marshal.ReadInt64(property.Data);
                    break;
                case "video-params/h" when property.Format == (int)MpvFormat.Int64:
                    _height = (int)Marshal.ReadInt64(property.Data);
                    break;
                case "speed" when property.Format == (int)MpvFormat.Double:
                    _speed = PlaybackSpeed.Clamp(Marshal.PtrToStructure<double>(property.Data));
                    break;
                case "path" when property.Format == (int)MpvFormat.String:
                    // Event property strings are owned by mpv and freed with the next event.
                    // Calling mpv_free here causes an access violation on channel changes.
                    _hasFile = Marshal.ReadIntPtr(property.Data) != IntPtr.Zero;
                    break;
            }
        }

        if (skipTo is { } target && !paused)
        {
            var seconds = (target / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
            if (Command("seek", seconds, "absolute") >= 0)
            {
                _diagnostics.Event("skip/auto", $"to={seconds}s");
            }
        }

        if (publish)
        {
            PublishState();
        }
    }

    private static readonly string[] StreamInfoProperties =
    [
        "file-format",
        "video-codec",
        "video-format",
        "video-params/w",
        "video-params/h",
        "video-params/color-trc",
        "video-params/colorspace",
        "video-params/color-primaries",
        "video-params/interlaced",
        "container-fps",
        "estimated-vf-fps",
        "video-bitrate",
        "audio-codec",
        "audio-params/channel-count",
        "audio-params/sample-rate",
        "audio-bitrate",
        "hwdec-current",
        "audio-out",
        "current-ao",
        "demuxer-cache-state",
    ];

    private void ResetStreamInfoLocked()
    {
        _streamInfo = MpvStreamInfo.Empty;
        _lastStreamInfoRefreshTicks = 0;
    }

    private void RefreshStreamInfoLocked()
    {
        if (_handle is null || _handle.IsClosed || _handle.IsInvalid)
        {
            return;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in StreamInfoProperties)
        {
            var pointer = IntPtr.Zero;
            try
            {
                pointer = MpvNative.GetPropertyString(_handle.DangerousGetHandle(), name);
                if (pointer != IntPtr.Zero)
                {
                    var value = Marshal.PtrToStringUTF8(pointer);
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        values[name] = value;
                    }
                }
            }
            catch (InvalidOperationException)
            {
                // This mpv build or stream does not expose the optional property.
            }
            finally
            {
                if (pointer != IntPtr.Zero)
                {
                    MpvNative.Free(pointer);
                }
            }
        }

        _streamInfo = MpvStreamInfo.FromProperties(
            values,
            _request?.Url,
            _settings.Passthrough,
            _bufferInfo);
        _lastStreamInfoRefreshTicks = Environment.TickCount64;
    }

    private void PublishState()
    {
        PlaybackState snapshot;
        lock (_gate)
        {
            if (_hasFile && Environment.TickCount64 - _lastStreamInfoRefreshTicks >= 2000)
            {
                RefreshStreamInfoLocked();
            }

            snapshot = new PlaybackState(
                _hasFile && !_paused,
                _paused,
                _position,
                _duration,
                _width,
                _height,
                _error,
                _endReached,
                Capabilities.Engine,
                _speed,
                MpvStartLadder.Label(_startRung),
                _bufferInfo,
                _streamInfo,
                IsBuffering: _buffering,
                StalledSinceMs: _stallSinceTicks);
        }

        // Observers can marshal to the UI thread. Never call them while holding _gate.
        _states.Publish(snapshot);
    }

    private int Command(params string[] args)
    {
        // Stop/seek can race the first Open's initialization (or Dispose): with no live
        // handle there is nothing to command — report failure instead of dereferencing null.
        if (_handle is null || _handle.IsClosed || _handle.IsInvalid)
        {
            return -1;
        }

        var pointers = new IntPtr[args.Length + 1];
        for (var i = 0; i < args.Length; i++)
        {
            pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
        }

        try
        {
            return MpvNative.Command(_handle!.DangerousGetHandle(), pointers);
        }
        finally
        {
            foreach (var pointer in pointers)
            {
                if (pointer != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(pointer);
                }
            }
        }
    }

    private void SetOption(string name, string value) =>
        Check(MpvNative.SetOptionString(_handle!.DangerousGetHandle(), name, value), $"set {name}");

    private void SetProperty(string name, string value) =>
        Check(MpvNative.SetPropertyString(_handle!.DangerousGetHandle(), name, value), $"set {name}");

    private void TrySetOption(string name, string value)
    {
        lock (_gate)
        {
            if (_disposed || _handle is null || _handle.IsClosed || _handle.IsInvalid)
            {
                return;
            }

            try
            {
                SetOption(name, value);
            }
            catch (InvalidOperationException)
            {
                // Engine-dependent options are skipped when this mpv build lacks them.
            }
        }
    }

    private void TrySetProperty(string name, string value)
    {
        lock (_gate)
        {
            if (_disposed || !_initialized || _handle is null || _handle.IsClosed || _handle.IsInvalid)
            {
                return;
            }

            try
            {
                SetProperty(name, value);
            }
            catch (InvalidOperationException)
            {
                // Optional properties can be unavailable, or the player may be disposed mid-update.
            }
        }
    }

    private void Check(int result, string operation)
    {
        if (result < 0)
        {
            var detail = MpvNative.DescribeError(result);
            _diagnostics.Error("mpv-command", new InvalidOperationException($"{operation}: {detail}"));
            throw new InvalidOperationException($"{operation}: {detail}");
        }
    }

    /// <summary>Thrown when libmpv cannot create a player; the UI shows an explicit refusal.</summary>
    public sealed class MpvUnavailableException : InvalidOperationException
    {
        public const string Code = "mpv.unavailable";

        public MpvUnavailableException()
            : base("mpv_create failed")
        {
        }
    }

    private sealed class NullPlaybackDiagnostics : IPlaybackDiagnostics
    {
        internal static readonly NullPlaybackDiagnostics Instance = new();

        public void Event(string name, string? detail = null)
        {
        }

        public void Error(string name, Exception exception)
        {
        }
    }
}
