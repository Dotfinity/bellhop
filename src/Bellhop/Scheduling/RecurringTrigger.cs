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
/// The most recent due instant is on time when the trigger reaches it no more than MisfireThreshold after it, by the
/// store's clock, and then gets its occurrence whatever the misfire policy; every other due instant is missed
/// (<see cref="DueInstants"/>). RunOnce creates one occurrence, for the most recent due instant, which covers every
/// missed one; Skip creates one for the on-time instant only; RunAll creates one for each of the most recent instants,
/// up to its maximum, and drops the older ones. Occurrences are created oldest first.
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

    /// <summary>Triggers every due job once, unless the maintenance pause is on.</summary>
    /// <returns>Whether to run again at once: a full batch was due, or a write lost and its job is to be read again.</returns>
    public async Task<bool> TriggerDueAsync(IJobStore store, CancellationToken ct)
    {
        var due = await store.GetDueRecurringJobsAsync(BatchSize, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from GetDueRecurringJobsAsync; it must return the due recurring jobs.");
        if (due.Count == 0)
        {
            return false;
        }

        // Every write would lose while maintenance is on, so none is tried.
        var controls = await store.GetProcessingControlsAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned nothing from GetProcessingControlsAsync; it must return the controls.");
        if (controls.MaintenanceOn)
        {
            return false;
        }

        var now = await store.GetUtcNowAsync(ct).ConfigureAwait(false);
        var lost = false;
        var failures = new List<Exception>();
        foreach (var job in due)
        {
            try
            {
                lost |= !await TriggerAsync(store, job, now, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failures.Add(exception);
            }
        }

        return failures.Count switch
        {
            0 => lost || due.Count >= BatchSize,
            1 => throw failures[0],
            _ => throw new AggregateException($"Bellhop could not trigger {failures.Count} of the recurring jobs that are due.", failures),
        };
    }

    /// <returns>False when the write lost; true when it landed or there was nothing this node could write.</returns>
    private async Task<bool> TriggerAsync(IJobStore store, RecurringJobRecord stored, DateTimeOffset now, CancellationToken ct)
    {
        // The store's clock can have gone back since it found the job due; the job is then due again later.
        if (stored is not { State: RecurringJobState.Active, NextRunAt: { } nextRunAt } || nextRunAt > now || Plan(stored, nextRunAt, now) is not { } plan)
        {
            return true;
        }

        try
        {
            var result = await store.WriteRecurringJobAsync(plan.Write, misses.Node, ct).ConfigureAwait(false);
            if (result is null)
            {
                BellhopLog.RecurringWriteLost(logger, stored.Name, "trigger");
                return false;
            }

            _skipWarnedAt.Remove(stored.Name);
            await ReportAsync(store, stored, plan, result, ct).ConfigureAwait(false);
            return true;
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
                return new TriggerPlan(RecurringJobWrite.Trigger(stored, firstInWindow, landsBefore: null, [], missed: null), null, [], threshold);
            }

            var due = DueInstants.Scan(schedule, zone, start, now, threshold, maxRunAll);

            IReadOnlyList<DateTimeOffset> instants = stored.MisfirePolicy switch
            {
                MisfirePolicy.Skip => due.OnTime,
                MisfirePolicy.RunAll => due.MostRecent,
                _ => [due.Newest!.Value],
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
            return new TriggerPlan(write, due, instants, threshold);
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
                // The instants kept are the most recent ones, so the late ones among them come first.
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
        var (due, instants, threshold) = (plan.Due!, plan.Instants, plan.Threshold);
        var next = plan.Write.Replacement?.NextRunAt;
        switch (stored.MisfirePolicy)
        {
            case MisfirePolicy.Skip:
                BellhopLog.RecurringMissDropped(logger, missed.Count, stored.Name, missed.First, missed.Last, threshold, instants.Count, next);
                break;
            case MisfirePolicy.RunAll when instants.Count == due.Count:
                BellhopLog.RecurringMissRunAll(
                    logger, missed.Count, stored.Name, missed.First, missed.Last, threshold, instants.Count, instants[0], instants[^1], next);
                break;
            case MisfirePolicy.RunAll:
                BellhopLog.RecurringMissRunAllDropped(
                    logger,
                    missed.Count,
                    stored.Name,
                    missed.First,
                    missed.Last,
                    threshold,
                    stored.MaxRunAllOccurrences,
                    instants.Count,
                    instants[0],
                    instants[^1],
                    due.Count - instants.Count,
                    due.First!.Value,
                    due.BeforeMostRecent!.Value,
                    next);
                break;
            default:
                // A store whose answer broke the contract may have returned no occurrence; the miss is still logged.
                var occurrence = result.Occurrences.Count > 0 ? result.Occurrences[0].Occurrence : null;
                BellhopLog.RecurringMissCaughtUp(
                    logger, missed.Count, stored.Name, missed.First, missed.Last, threshold, occurrence?.Id, instants[0], occurrence?.State, next);
                break;
        }
    }

    // Due is null for a write that only moves the next run into the validity window.
    private sealed record TriggerPlan(RecurringJobWrite Write, DueInstants? Due, IReadOnlyList<DateTimeOffset> Instants, TimeSpan Threshold);
}
