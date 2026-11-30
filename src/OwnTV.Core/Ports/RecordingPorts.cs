namespace OwnTV.Core.Ports;

public enum LocalRecordingState
{
    Recording = 0,
    Completed = 1,
    Failed = 2,
    Refused = 3
}

/// <summary>State of a local <c>.ts</c> capture. No key material, token or credential is stored.</summary>
public sealed record LocalRecording(
    long Id,
    long ScheduleId,
    string ChannelKey,
    string ChannelName,
    string Title,
    string TargetPath,
    LocalRecordingState State,
    long StartUtcMs,
    long EndUtcMs,
    long Bytes = 0,
    string? Error = null,
    long UpdatedAtUtcMs = 0);

public interface IRecordingStore
{
    Task<IReadOnlyList<LocalRecording>> ListAsync(CancellationToken ct = default);

    Task<LocalRecording?> GetByScheduleAsync(long scheduleId, CancellationToken ct = default);

    Task<LocalRecording> AddAsync(LocalRecording recording, CancellationToken ct = default);

    Task UpdateAsync(LocalRecording recording, CancellationToken ct = default);
}

/// <summary>One-shot guard so a reminder does not fire on every scheduler tick.</summary>
public interface IReminderFireStore
{
    Task<bool> MarkOnceAsync(long scheduleId, long firedAtUtcMs, CancellationToken ct = default);
}
