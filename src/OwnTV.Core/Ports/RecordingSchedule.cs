namespace OwnTV.Core.Ports;

/// <summary>
/// A local programme schedule. A row without <see cref="Capture"/> is a reminder; a capture row
/// records the stream to a local <c>.ts</c> file and never holds credentials or key material.
/// </summary>
public sealed record RecordingSchedule(
    long Id,
    string ChannelKey,
    string ChannelName,
    string Title,
    long StartUtcMs,
    long EndUtcMs,
    string? LogoUrl = null,
    long CreatedAtUtcMs = 0,
    bool Capture = false,
    int LeadMinutes = 5);

public interface IRecordingScheduleStore
{
    Task<RecordingSchedule> AddAsync(RecordingSchedule schedule, CancellationToken ct = default);

    Task<IReadOnlyList<RecordingSchedule>> ListAsync(CancellationToken ct = default);

    Task RemoveAsync(long id, CancellationToken ct = default);
}
