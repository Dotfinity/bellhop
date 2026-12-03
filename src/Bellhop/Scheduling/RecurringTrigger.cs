using Bellhop.Logging;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Scheduling;

/// <summary>
/// Triggers the recurring jobs that are due: for each, one compare-and-set write that moves its next run on and creates
/// the occurrences its misfire policy calls for, which the store decides by the overlap policy in the same write.
/// </summary>
/// <remarks>
/// <para>
/// The write is conditional on the job as read, on the maintenance pause being off, and on the store's clock not having
/// reached the time from which this trigger's judgement of the due instants would change. So however many nodes trigger
/// at once, each due instant gets at most one occurrence, and a trigger that loses changes nothing: the next pass reads
/// the job again and decides anew. Only the node whose write landed logs the miss and raises its event.
/// </para>
/// <para>
/// Each due instant is on time when the trigger reaches it no more than MisfireThreshold after it, by the store's clock,
/// and then gets its occurrence whatever the misfire policy; only the others are missed (<see cref="DueInstants"/>).
/// RunOnce lets the oldest on-time occurrence cover the missed instants, or creates one for the most recent due instant
/// when none is on time; Skip creates none for them; RunAll creates one for each of the most recent missed instants that
/// fit in its maximum with the on-time ones, and drops the older ones. Occurrences are created oldest first. One write
/// creates at most <see cref="RecurringJobRecord.MaxRunAllLimit"/> on-time occurrences; with more due it moves the next
/// run only to the first it left, and the trigger runs again at once.
/// </para>
/// <para>
/// One job's failure does not hold back the others in the batch: each is written and reported apart, and the pass
/// then fails with what failed, for the duty's failure streak. A write that landed is reported in full, its miss
/// included, before any failure of its report is thrown.
/// </para>
/// <para>Not thread-safe: the trigger duty's one loop owns it.</para>
/// </remarks>
internal sealed class RecurringTrigger(
    DeclaredRecurringJobs code,
    RecurringOccurrences occurrences,
    RecurringMissReports misses,
    IOptions<BellhopOptions> options,
    TimeProvider time,
    ILogger<RecurringTrigger> logger)
{
    /// <summary>The most due jobs one pass reads.</summary>
    public const int BatchSize = 1000;

    // The last warning for each job this node cannot trigger, so a job due on every poll warns once a minute.
    private readonly Dictionary<string, DateTimeOffset> _skipWarnedAt = new(StringComparer.Ordinal);

    // By this node's clock, the next run of each job this node wrote whose next instant was no more than PollInterval
    // away: a later pass that writes only other jobs, or none, still names it, so a schedule faster than PollInterval
    // keeps a pass per instant. A slower job needs no memory: a pass at most PollInterval late finds one instant of it.
    private readonly Dictionary<string, DateTimeOffset> _dueSoon = new(StringComparer.Ordinal);

    /// <summary>Triggers every due job once, unless the maintenance pause is on.</summary>
    /// <returns>
    /// Whether to run again at once, and the earliest time, by this node's clock, at which a job falls due again: the next
    /// run of each job whose write landed and covered all its due instants, of each job read as due whose next run the
    /// store's clock had gone back to before, and of each job an earlier pass wrote that falls due within PollInterval
    /// of that pass and has not yet come. None when there is no such job.
    /// </returns>
    public async Task<TriggerPass> TriggerDueAsync(IJobStore store, CancellationToken ct)
    {
        var due = await store.GetDueRecurringJobsAsync(BatchSize, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from GetDueRecurringJobsAsync; it must return the due recurring jobs.");
        if (due.Count == 0)
        {
            return new TriggerPass(RunAgain: false, NextDueAt: Earliest(null));
        }

        // Every write would lose while maintenance is on, so none is tried.
        var controls = await store.GetProcessingControlsAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned nothing from GetProcessingControlsAsync; it must return the controls.");
        if (controls.MaintenanceOn)
        {
            return new TriggerPass(RunAgain: false, NextDueAt: Earliest(null));
        }

        var now = await store.GetUtcNowAsync(ct).ConfigureAwait(false);
        var nodeAfterRead = time.GetUtcNow();
        var again = false;
        DateTimeOffset? nextDue = null;
        var failures = new List<Exception>();
        foreach (var job in due)
        {
            try
            {
                var (jobAgain, jobNextDue) = await TriggerAsync(store, job, now, ct).ConfigureAwait(false);
                again |= jobAgain;
                var at = jobNextDue is { } instant ? OnNodeClock(instant, now, nodeAfterRead) : null;
                Remember(job.Name, at, nodeAfterRead);
                if (at is { } next && (nextDue is null || next < nextDue))
                {
                    nextDue = next;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _dueSoon.Remove(job.Name);
                failures.Add(exception);
            }
        }

        return failures.Count switch
        {
            0 => new TriggerPass(again || due.Count >= BatchSize, Earliest(nextDue)),
            1 => throw failures[0],
            _ => throw new AggregateException($"Bellhop could not trigger {failures.Count} of the recurring jobs that are due.", failures),
        };
    }

    /// <summary>
    /// A store time as this node's clock will show it. The store read its clock before the call returned, so by
    /// <paramref name="nodeAfterRead"/> its clock was at least <paramref name="storeNow"/>: waking at the same distance
    /// past it finds the instant come by the store's clock. Null for one beyond this node's calendar.
    /// </summary>
    private static DateTimeOffset? OnNodeClock(DateTimeOffset instant, DateTimeOffset storeNow, DateTimeOffset nodeAfterRead)
    {
        var distance = instant - storeNow;
        return distance <= DateTimeOffset.MaxValue - nodeAfterRead ? nodeAfterRead + distance : null;
    }

    private void Remember(string name, DateTimeOffset? nextDueAt, DateTimeOffset nodeAfterRead)
    {
        if (nextDueAt is { } at && at - nodeAfterRead <= options.Value.PollInterval)
        {
            _dueSoon[name] = at;
        }
        else
        {
            _dueSoon.Remove(name);
        }
    }

    /// <summary>
    /// The earlier of <paramref name="nextDue"/> and the next runs remembered from earlier passes, once those that have
    /// come are forgotten: a pass that ran at or after one either wrote its job or found another node had.
    /// </summary>
    private DateTimeOffset? Earliest(DateTimeOffset? nextDue)
    {
        var nodeNow = time.GetUtcNow();
        foreach (var (name, at) in _dueSoon)
        {
            if (at <= nodeNow)
            {
                _dueSoon.Remove(name);
            }
            else if (nextDue is null || at < nextDue)
            {
                nextDue = at;
            }
        }

        return nextDue;
    }

    /// <returns>
    /// Again: true when the job is to be triggered again at once, because the write lost or it landed and left due
    /// instants for the next write. NextDue: by the store's clock, the job's next run when its write landed with none
    /// left, or its next run when the store's clock has gone back to before it; otherwise null.
    /// </returns>
    private async Task<(bool Again, DateTimeOffset? NextDue)> TriggerAsync(
        IJobStore store, RecurringJobRecord stored, DateTimeOffset now, CancellationToken ct)
    {
        if (stored is not { State: RecurringJobState.Active, NextRunAt: { } nextRunAt })
        {
            return (false, null);
        }

        // The store's clock can have gone back since it found the job due; the job is then due again later.
        if (nextRunAt > now)
        {
            return (false, nextRunAt);
        }

        if (Plan(stored, nextRunAt, now) is not { } plan)
        {
            return (false, null);
        }

        try
        {
            var result = await store.WriteRecurringJobAsync(plan.Write, misses.Node, ct).ConfigureAwait(false);
            if (result is null)
            {
                BellhopLog.RecurringWriteLost(logger, stored.Name, "trigger");
                return (true, null);
            }

            _skipWarnedAt.Remove(stored.Name);
            await ReportAsync(store, stored, plan, result, ct).ConfigureAwait(false);
            return plan.MoreDue ? (true, null) : (false, plan.Write.Replacement?.NextRunAt);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Bellhop could not trigger the recurring job \"{stored.Name}\": {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Logs and raises what a landed write did: each occurrence it decided, and then its miss, also when reporting an
    /// occurrence failed, since the store has recorded the miss either way.
    /// </summary>
    /// <exception cref="InvalidOperationException">The store's answer breaks the contract.</exception>
    private async Task ReportAsync(IJobStore store, RecurringJobRecord stored, TriggerPlan plan, RecurringJobWriteResult result, CancellationToken ct)
    {
        try
        {
            if (result.Occurrences.Count != plan.Write.Occurrences.Count)
            {
                throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} reported {result.Occurrences.Count} occurrences from the trigger of the recurring job " +
                    $"\"{stored.Name}\", which created {plan.Write.Occurrences.Count}; it must return what it decided for each. Its write landed.");
            }

            foreach (var decision in result.Occurrences)
            {
                await occurrences.ReportAsync(store, decision, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (plan.Write.Missed is { } missed)
            {
                LogMiss(stored, plan, missed, result);
                await misses.RaiseAsync(result.Miss, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The trigger's write for the job's due instants; null, with a warning, when this node cannot build it.</summary>
    private TriggerPlan? Plan(RecurringJobRecord stored, DateTimeOffset nextRunAt, DateTimeOffset now)
    {
        try
        {
            var threshold = options.Value.MisfireThreshold;
            var (schedule, zone) = code.ScheduleOf(stored);
            var maxRunAll = stored.MisfirePolicy == MisfirePolicy.RunAll ? stored.MaxRunAllOccurrences : 1;
            // A node of an earlier release ignores the validity window, so the next run it stored can lie outside it.
            // The scan then starts at the window's first instant from there; with none due yet, the write only moves
            // the next run to that instant, or to none once the window has ended.
            var firstInWindow = stored.ActiveFrom is null && stored.ActiveUntil is null
                ? nextRunAt
                : Scheduling.Schedule.NextOccurrence(schedule, nextRunAt.AddTicks(-1), zone);
            if (firstInWindow is not { } start || start > now)
            {
                return new TriggerPlan(RecurringJobWrite.Trigger(stored, firstInWindow, landsBefore: null, [], missed: null), [], now, threshold, LastDropped: null, MoreDue: false);
            }

            var due = DueInstants.Scan(schedule, zone, start, now, threshold, maxRunAll);

            var (instants, lastDropped) = stored.MisfirePolicy switch
            {
                MisfirePolicy.Skip => (due.OnTime, null),
                MisfirePolicy.RunAll => RunAll(due),
                _ => (due.OnTime.Count > 0 ? due.OnTime : [due.Newest!.Value], (DateTimeOffset?)null),
            };

            var created = new List<NewOccurrence>(instants.Count);
            if (instants.Count > 0)
            {
                var first = occurrences.Prepare(stored, job: null, instants[0]);
                created.Add(first);
                created.AddRange(instants.Skip(1).Select(at =>
                    new NewOccurrence(stored.Name, first.Job, first.OverlapPolicy, first.MaxQueuedOccurrences, at)));
            }

            var write = RecurringJobWrite.Trigger(stored, due.NextAfterNow, due.TriggerLandsBefore(threshold), created, Missed(stored, due, instants));
            return new TriggerPlan(write, instants, now, threshold, lastDropped, due.Partial);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var at = time.GetUtcNow();
            if (!_skipWarnedAt.TryGetValue(stored.Name, out var warned) || at - warned >= TimeSpan.FromMinutes(1))
            {
                _skipWarnedAt[stored.Name] = at;
                BellhopLog.RecurringTriggerSkipped(logger, stored.Name, exception.Message, exception);
            }

            return null;
        }
    }

    /// <summary>
    /// What RunAll creates, oldest first: every on-time instant, and before them as many of the most recent late ones as
    /// fit in its maximum, which the scan kept as its most recent instants; and the last late instant it drops, if any.
    /// </summary>
    private static (IReadOnlyList<DateTimeOffset> Instants, DateTimeOffset? LastDropped) RunAll(DueInstants due)
    {
        // The on-time instants are the newest, so the late ones among the most recent come first.
        var keptLate = Math.Max(0, due.MostRecent.Count - due.OnTime.Count);
        IReadOnlyList<DateTimeOffset> instants = [.. due.MostRecent.Take(keptLate), .. due.OnTime];
        var lastDropped = keptLate == due.Late ? null : keptLate > 0 ? due.BeforeMostRecent : due.NewestLate;
        return (instants, lastDropped);
    }

    /// <summary>The late instants and how the policy handles them; null when every due instant is on time.</summary>
    private static MissedInstants? Missed(RecurringJobRecord stored, DueInstants due, IReadOnlyList<DateTimeOffset> instants)
    {
        if (due.Late == 0)
        {
            return null;
        }

        var (first, last) = (due.First!.Value, due.NewestLate!.Value);
        switch (stored.MisfirePolicy)
        {
            case MisfirePolicy.Skip:
                return new MissedInstants(first, last, due.Late, due.Late, RecurringMissDropReason.MisfirePolicy);
            case MisfirePolicy.RunAll:
                // The late instants kept come first, before the on-time ones.
                var caughtUp = instants.Count(at => at <= last);
                var dropped = due.Late - caughtUp;
                return new MissedInstants(
                    first, last, due.Late, dropped, dropped == 0 ? null : RecurringMissDropReason.MisfirePolicy, caughtUp);
            default:
                return new MissedInstants(first, last, due.Late, dropped: 0, droppedBy: null, catchUpOccurrences: 1);
        }
    }

    private void LogMiss(RecurringJobRecord stored, TriggerPlan plan, MissedInstants missed, RecurringJobWriteResult result)
    {
        var (instants, threshold) = (plan.Instants, plan.Threshold);
        // The least late of the missed instants, by the store time the trigger judged them at.
        var lateBy = plan.Now - missed.Last;
        var next = plan.Write.Replacement?.NextRunAt;
        switch (stored.MisfirePolicy)
        {
            case MisfirePolicy.Skip:
                BellhopLog.RecurringMissDropped(logger, missed.Count, stored.Name, missed.First, missed.Last, lateBy, threshold, instants.Count, next);
                break;
            case MisfirePolicy.RunAll when missed.Dropped == 0:
                BellhopLog.RecurringMissRunAll(
                    logger, missed.Count, stored.Name, missed.First, missed.Last, lateBy, threshold, instants.Count, instants[0], instants[^1], next);
                break;
            case MisfirePolicy.RunAll:
                BellhopLog.RecurringMissRunAllDropped(
                    logger,
                    missed.Count,
                    stored.Name,
                    missed.First,
                    missed.Last,
                    lateBy,
                    threshold,
                    stored.MaxRunAllOccurrences,
                    instants.Count,
                    instants[0],
                    instants[^1],
                    missed.Dropped,
                    missed.First,
                    plan.LastDropped!.Value,
                    next);
                break;
            default:
                // A store whose answer broke the contract may have returned no occurrence; the miss is still logged.
                var occurrence = result.Occurrences.Count > 0 ? result.Occurrences[0].Occurrence : null;
                BellhopLog.RecurringMissCaughtUp(
                    logger, missed.Count, stored.Name, missed.First, missed.Last, lateBy, threshold, occurrence?.Id, instants[0], occurrence?.State, next);
                break;
        }
    }

    // MoreDue: the write covers only some of the due instants, and leaves its next run on the first it did not.
    private sealed record TriggerPlan(
        RecurringJobWrite Write,
        IReadOnlyList<DateTimeOffset> Instants,
        DateTimeOffset Now,
        TimeSpan Threshold,
        DateTimeOffset? LastDropped,
        bool MoreDue);
}
