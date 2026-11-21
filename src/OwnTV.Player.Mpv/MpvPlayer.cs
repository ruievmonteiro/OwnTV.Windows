using System.Globalization;
using System.Runtime.InteropServices;
using OwnTV.Application.Ports;
using OwnTV.Player.Mpv.Native;

namespace OwnTV.Player.Mpv;

/// <summary>
/// M0 spike implementation: creates libmpv, binds it to the HWND supplied by the WPF host,
/// and translates observed properties into <see cref="PlaybackState"/> notifications.
/// </summary>
public sealed class MpvPlayer : IPlaybackService, IDisposable
{
    private readonly PlaybackStateObservable _states = new();
    private readonly object _gate = new();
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
    private string? _error;

    public nint HostHandle
    {
        get => _hostHandle;
        set => _hostHandle = value;
    }

    public IObservable<PlaybackState> State => _states;

    public Task OpenAsync(PlaybackRequest request, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        lock (_gate)
        {
            if (!_initialized)
            {
                EnsureCreated();
                SetOption("wid", _hostHandle.ToString(CultureInfo.InvariantCulture));
                SetOption("vo", "gpu");
                SetOption("hwdec", "auto-safe");
                SetOption("force-window", "yes");
                SetOption("keep-open", "yes");
                SetOption("idle", "yes");

                Check(MpvNative.Initialize(_handle!.DangerousGetHandle()), "mpv_initialize");
                _initialized = true;
                ObserveProperties();
                StartEventLoop();
            }
            else
            {
                SetProperty("wid", _hostHandle.ToString(CultureInfo.InvariantCulture));
            }

            SetOption("user-agent", string.IsNullOrWhiteSpace(request.UserAgent)
                ? "OwnTV/1.0"
                : request.UserAgent);
            SetOption("referrer", request.Referer ?? string.Empty);

            _hasFile = true;
            _error = null;
            _position = TimeSpan.Zero;
            _duration = TimeSpan.Zero;
            _width = 0;
            _height = 0;
            _paused = false;
            SetProperty("pause", "no");
        }

        return Task.Run(() =>
        {
            var result = request.StartPositionSeconds is > 0
                ? Command(
                    "loadfile", request.Url, "replace", "-1",
                    "start=" + request.StartPositionSeconds.Value.ToString(CultureInfo.InvariantCulture))
                : Command("loadfile", request.Url, "replace");
            Check(result, "loadfile");
            PublishState();
        }, ct);
    }

    public Task StopAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() => Command("stop"), ct);
    }

    public Task SetPausedAsync(bool paused, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() => SetProperty("pause", paused ? "yes" : "no"), ct);
    }

    public Task SeekAsync(long seconds, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(
            () => Check(Command("seek", seconds.ToString(CultureInfo.InvariantCulture), "relative"), "seek"),
            ct);
    }

    public Task SetVolumeAsync(double volume, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var value = Math.Clamp(volume, 0, 200).ToString("0.##", CultureInfo.InvariantCulture);
        return Task.Run(() => SetProperty("volume", value), ct);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _events?.Cancel();
        try
        {
            if (_initialized && _handle is { IsInvalid: false })
            {
                Command("quit");
            }

            _eventTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            // Teardown must never throw from Dispose.
        }
        finally
        {
            _events?.Dispose();
            _handle?.Dispose();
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
            throw new InvalidOperationException("mpv_create failed");
        }

        var safe = new MpvHandle();
        safe.Assign(handle);
        _handle = safe;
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
    }

    private void StartEventLoop()
    {
        _events = new CancellationTokenSource();
        var token = _events.Token;
        _eventTask = Task.Run(() => EventLoop(token), token);
    }

    private void EventLoop(CancellationToken token)
    {
        var handle = _handle!.DangerousGetHandle();
        while (!token.IsCancellationRequested)
        {
            if (_handle.IsInvalid || _handle.IsClosed)
            {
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
                case MpvEventId.Shutdown:
                    return;
                case MpvEventId.PropertyChange:
                    OnPropertyChanged(ev.Data);
                    break;
                case MpvEventId.EndFile:
                    lock (_gate)
                    {
                        _hasFile = false;
                        var reason = ev.Data == IntPtr.Zero ? 0 : Marshal.ReadInt32(ev.Data, 0);
                        var error = ev.Data == IntPtr.Zero ? 0 : Marshal.ReadInt32(ev.Data, 4);
                        _error = MpvPlaybackError.FromEndFile(reason, error);
                    }

                    PublishState();
                    break;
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

        lock (_gate)
        {
            switch (name)
            {
                case "time-pos" when property.Format == (int)MpvFormat.Double:
                    _position = TimeSpan.FromSeconds(Marshal.PtrToStructure<double>(property.Data));
                    break;
                case "duration" when property.Format == (int)MpvFormat.Double:
                    _duration = TimeSpan.FromSeconds(Marshal.PtrToStructure<double>(property.Data));
                    break;
                case "pause" when property.Format == (int)MpvFormat.Flag:
                    _paused = Marshal.ReadInt32(property.Data) != 0;
                    break;
                case "video-params/w" when property.Format == (int)MpvFormat.Int64:
                    _width = (int)Marshal.ReadInt64(property.Data);
                    break;
                case "video-params/h" when property.Format == (int)MpvFormat.Int64:
                    _height = (int)Marshal.ReadInt64(property.Data);
                    break;
                case "path":
                    _hasFile = Marshal.ReadIntPtr(property.Data) != IntPtr.Zero;
                    break;
            }
        }

        PublishState();
    }

    private void PublishState()
    {
        lock (_gate)
        {
            _states.Publish(new PlaybackState(
                _hasFile && !_paused,
                _paused,
                _position,
                _duration,
                _width,
                _height,
                _error));
        }
    }

    private int Command(params string[] args)
    {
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

    private static void Check(int result, string operation)
    {
        if (result < 0)
        {
            throw new InvalidOperationException($"{operation}: {MpvNative.DescribeError(result)}");
        }
    }
}
