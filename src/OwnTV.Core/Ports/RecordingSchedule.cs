namespace OwnTV.Core.Ports;

/// <summary>
/// A local reminder for a future programme. Windows has no capture service, so a schedule is kept
/// as data only; the user is responsible for opening the channel when it starts.
/// </summary>
public sealed record RecordingSchedule(
    long Id,
    string ChannelKey,
    string ChannelName,
    string Title,
    long StartUtcMs,
    long EndUtcMs,
    string? LogoUrl = null,
    long CreatedAtUtcMs = 0);

public interface IRecordingScheduleStore
{
    Task<RecordingSchedule> AddAsync(RecordingSchedule schedule, CancellationToken ct = default);

    Task<IReadOnlyList<RecordingSchedule>> ListAsync(CancellationToken ct = default);

    Task RemoveAsync(long id, CancellationToken ct = default);
}
