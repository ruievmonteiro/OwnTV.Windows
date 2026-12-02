using System.Timers;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Core.Reminder;
using Timer = System.Timers.Timer;

namespace OwnTV.Application.Recording;

/// <summary>
/// Polls local schedules: fires due prompts once and starts/complete local captures. All times come
/// from the machine clock; no notification server, account or second playback engine is involved.
/// </summary>
public sealed class RecordingManager : IAsyncDisposable
{
    private readonly IRecordingScheduleStore _schedules;
    private readonly IRecordingStore _recordings;
    private readonly IReminderFireStore _fired;
    private readonly RecordingEngine _engine;
    private readonly Timer _timer = new(15_000);
    private int _ticking;

    public RecordingManager(
        IRecordingScheduleStore schedules,
        IRecordingStore recordings,
        IReminderFireStore fired,
        RecordingEngine engine)
    {
        _schedules = schedules;
        _recordings = recordings;
        _fired = fired;
        _engine = engine;
        _timer.Elapsed += OnElapsed;
        _engine.Changed += (_, recording) => RecordingChanged?.Invoke(this, recording);
    }

    public event EventHandler<RecordingSchedule>? ReminderDue;

    public event EventHandler<LocalRecording>? RecordingChanged;

    /// <summary>Optional shell hook for background failures; no logger lives in Application.</summary>
    public Action<Exception>? OnError { get; set; }

    public Func<string, Channel?>? ChannelLookup
    {
        get => _engine.ChannelLookup;
        set => _engine.ChannelLookup = value;
    }

    /// <summary>Lists local captures without blocking the caller thread.</summary>
    public Task<IReadOnlyList<LocalRecording>> ListAsync(CancellationToken ct = default) =>
        _recordings.ListAsync(ct);

    public void Start()
    {
        _timer.Start();
        _ = TickAsync();
    }

    private void OnElapsed(object? sender, ElapsedEventArgs e) => _ = TickAsync();

    public async Task TickAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _ticking, 1) != 0)
        {
            return;
        }

        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var schedules = await _schedules.ListAsync(ct).ConfigureAwait(false);
            foreach (var schedule in ReminderSchedule.Due(schedules, now))
            {
                if (await _fired.MarkOnceAsync(schedule.Id, now, ct).ConfigureAwait(false))
                {
                    ReminderDue?.Invoke(this, schedule);
                }
            }

            foreach (var schedule in schedules.Where(item =>
                         item.Capture && item.StartUtcMs <= now && item.EndUtcMs > now))
            {
                await _engine.StartAsync(schedule, ct).ConfigureAwait(false);
            }

            foreach (var recording in await _recordings.ListAsync(ct).ConfigureAwait(false))
            {
                if (recording.State == LocalRecordingState.Recording && now >= recording.EndUtcMs)
                {
                    _engine.Stop(recording.ScheduleId);
                }
            }
        }
        catch (Exception ex)
        {
            OnError?.Invoke(ex);
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _timer.Stop();
        _timer.Elapsed -= OnElapsed;
        _timer.Dispose();
        await _engine.DisposeAsync().ConfigureAwait(false);
    }
}
