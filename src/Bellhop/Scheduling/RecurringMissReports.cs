using Bellhop.Events;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Scheduling;

/// <summary>
/// Judges which due instants a recurring write passes over, and reports a miss once the write that recorded it has
/// committed: the log entry and <see cref="IJobEvents.OnRecurringMissed"/>, on this node.
/// </summary>
internal sealed class RecurringMissReports(JobEventDispatcher events, NodeIdentity identity, ILogger<RecurringMissReports> logger)
{
    /// <summary>
    /// The instants <paramref name="stored"/> has fallen due for, by <paramref name="now"/>, with no trigger run for
    /// them, which a write that moves its next run, or stops it, misses and drops; and the store time from which that
    /// judgement no longer holds. Only an active job misses instants.
    /// </summary>
    /// <param name="stored">The job as the writer read it.</param>
    /// <param name="now">The store's time the writer read.</param>
    /// <param name="droppedBy">What the write is, as the record names it.</param>
    /// <param name="scheduleOf">The job's schedule and zone, read only when an instant is overdue.</param>
    /// <remarks>
    /// A node that cannot evaluate the stored schedule, such as an application's own schedule its code no longer
    /// declares, knows only that NextRunAt is overdue: it counts that one instant, and sets no time limit.
    /// </remarks>
    public static (MissedInstants? Missed, DateTimeOffset? LandsBefore) PassedOver(
        RecurringJobRecord stored, DateTimeOffset now, RecurringMissDropReason droppedBy, Func<(ISchedule Schedule, TimeZoneInfo Zone)> scheduleOf)
    {
        if (stored is not { State: RecurringJobState.Active, NextRunAt: { } nextRunAt })
        {
            return (null, null);
        }

        // Nothing is overdue until NextRunAt, and from then on an instant is.
        if (nextRunAt > now)
        {
            return (null, nextRunAt);
        }

        DueInstants due;
        try
        {
            var (schedule, zone) = scheduleOf();
            due = DueInstants.Scan(schedule, zone, nextRunAt, now, TimeSpan.Zero, mostRecent: 1);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (new MissedInstants(nextRunAt, nextRunAt, 1, 1, droppedBy), null);
        }

        return (new MissedInstants(due.First!.Value, due.Newest!.Value, due.Count, due.Count, droppedBy), due.NextAfterNow);
    }

    /// <summary>The id of this node, which writes and reports.</summary>
    public string Node => identity.Id;

    /// <summary>
    /// Logs that a write that is not a trigger passed over <paramref name="missed"/>, and raises the event with the
    /// record the store wrote, if it kept one.
    /// </summary>
    public Task PassedOverAsync(string recurringJobName, MissedInstants missed, string write, RecurringMiss? recorded, CancellationToken ct)
    {
        BellhopLog.RecurringMissPassedOver(
            logger, missed.Count, recurringJobName, missed.First, missed.Last, write, missed.DroppedBy ?? RecurringMissDropReason.MisfirePolicy);
        return RaiseAsync(recorded, ct);
    }

    /// <summary>Raises <see cref="IJobEvents.OnRecurringMissed"/> for a recorded miss; nothing for none.</summary>
    public Task RaiseAsync(RecurringMiss? recorded, CancellationToken ct) =>
        recorded is null
            ? Task.CompletedTask
            : events.RecurringMissedAsync(
                new RecurringMissedEvent { RecurringJobName = recorded.RecurringJobName, Miss = recorded, Node = identity.Id }, ct);
}
