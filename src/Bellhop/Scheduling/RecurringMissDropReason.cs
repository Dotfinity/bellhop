namespace Bellhop.Scheduling;

/// <summary>What dropped a recurring job's missed due instants, as a <see cref="RecurringMiss"/> records it.</summary>
/// <remarks>Stores keep the member's value, so a value never changes and a removed member's value is never reused.</remarks>
public enum RecurringMissDropReason
{
    /// <summary>
    /// The trigger's misfire policy: <see cref="MisfirePolicy.Skip"/>, or <see cref="MisfirePolicy.RunAll"/> beyond its
    /// <see cref="RecurringJobOptions.MaxRunAllOccurrences"/>.
    /// </summary>
    MisfirePolicy = 0,

    /// <summary>A change of the schedule, its time mode, zone or validity window, which moved the next run past them.</summary>
    ScheduleChange = 1,

    /// <summary>The recurring job was paused while they were overdue.</summary>
    Paused = 2,

    /// <summary>The recurring job was orphaned while they were overdue.</summary>
    Orphaned = 3,

    /// <summary>The recurring job was removed while they were overdue.</summary>
    Removed = 4,
}
