using OwnTV.Core.Ports;

namespace OwnTV.Core.Reminder;

/// <summary>
/// Reminder arithmetic only — no timer, database or clock of its own. Schedules with
/// <see cref="RecordingSchedule.Capture"/> set are recordings; the others are prompts.
/// </summary>
public static class ReminderSchedule
{
    public const int DefaultLeadMinutes = 5;

    public static readonly IReadOnlyList<int> LeadChoices = [0, 1, 5];

    /// <summary>Maps a saved or user-supplied lead to the nearest canonical choice.</summary>
    public static int NormalizeLead(int minutes) =>
        LeadChoices.MinBy(choice => Math.Abs(choice - minutes));

    /// <summary>When the prompt should fire, or null once the programme has ended.</summary>
    public static long? WakeAtFor(RecordingSchedule schedule, long nowUtcMs)
    {
        var lead = NormalizeLead(schedule.LeadMinutes);
        var remindAt = schedule.StartUtcMs - lead * 60_000L;
        if (schedule.EndUtcMs <= nowUtcMs || nowUtcMs < remindAt)
        {
            return null;
        }

        // A late tick still fires before the programme ends; CanRemind governs creation, not firing.
        return Math.Max(remindAt, nowUtcMs);
    }

    /// <summary>The prompt's queue: due reminders while the programme is still on, soonest first.</summary>
    public static IReadOnlyList<RecordingSchedule> Due(
        IReadOnlyList<RecordingSchedule> schedules,
        long nowUtcMs) =>
        schedules
            .Where(schedule => !schedule.Capture &&
                               schedule.EndUtcMs > nowUtcMs &&
                               WakeAtFor(schedule, nowUtcMs) <= nowUtcMs)
            .OrderBy(schedule => schedule.StartUtcMs)
            .ToArray();

    /// <summary>A reminder cannot be set once a programme has started.</summary>
    public static bool CanRemind(long startUtcMs, long nowUtcMs) => startUtcMs > nowUtcMs;
}
