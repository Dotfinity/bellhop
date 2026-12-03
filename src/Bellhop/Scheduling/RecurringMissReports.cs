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
    /// declares, knows only that NextRunAt is overdue: it counts that one instant, sets no time limit, and keeps why, for
    /// the log entry.
    /// </remarks>
    public static PassOver PassedOver(
        RecurringJobRecord stored, DateTimeOffset now, RecurringMissDropReason droppedBy, Func<(ISchedule Schedule, TimeZoneInfo Zone)> scheduleOf)
    {
        if (stored is not { State: RecurringJobState.Active, NextRunAt: { } nextRunAt })
        {
            return default;
        }

        // Nothing is overdue until NextRunAt, and from then on an instant is.
        if (nextRunAt > now)
        {
            return new PassOver(null, nextRunAt, null);
        }

        DueInstants due;
        try
        {
            var (schedule, zone) = scheduleOf();
            // Every overdue instant is missed and counted, so the scan has no limit on how many it covers.
            due = DueInstants.Scan(schedule, zone, nextRunAt, now, TimeSpan.Zero, mostRecent: 1, maxOnTime: int.MaxValue);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new PassOver(new MissedInstants(nextRunAt, nextRunAt, 1, 1, droppedBy), null, exception);
        }

        return new PassOver(new MissedInstants(due.First!.Value, due.Newest!.Value, due.Count, due.Count, droppedBy), due.NextAfterNow, null);
    }

    /// <summary>The id of this node, which writes and reports.</summary>
    public string Node => identity.Id;

    /// <summary>
    /// Logs that a write that is not a trigger and landed passed over overdue instants, and raises the event with the
    /// record the store wrote, if it kept one; nothing when it passed over none.
    /// </summary>
    public Task PassedOverAsync(string recurringJobName, PassOver passOver, string write, RecurringMiss? recorded, CancellationToken ct)
    {
        if (passOver is not { Missed: { DroppedBy: { } droppedBy } missed })
        {
            return Task.CompletedTask;
        }

        BellhopLog.RecurringMissPassedOver(
            logger, missed.Count, recurringJobName, missed.First, missed.Last, write, droppedBy, passOver.Unevaluable);
        return RaiseAsync(recorded, ct);
    }

    /// <summary>Raises <see cref="IJobEvents.OnRecurringMissed"/> for a recorded miss; nothing for none.</summary>
    public Task RaiseAsync(RecurringMiss? recorded, CancellationToken ct) =>
        recorded is null
            ? Task.CompletedTask
            : events.RecurringMissedAsync(
                new RecurringMissedEvent { RecurringJobName = recorded.RecurringJobName, Miss = recorded, Node = identity.Id }, ct);

    /// <summary>
    /// What a write passes over: the overdue instants, the store time from which that no longer holds, and why the
    /// schedule could not be evaluated when only the first overdue instant is counted.
    /// </summary>
    public readonly record struct PassOver(MissedInstants? Missed, DateTimeOffset? LandsBefore, Exception? Unevaluable);
}
