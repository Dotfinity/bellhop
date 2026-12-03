using Bellhop.Logging;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Nodes;

/// <summary>
/// The background duty that triggers the recurring jobs that are due (<see cref="RecurringTrigger"/>). Only the worker
/// runs it, so a node without AddWorker triggers nothing.
/// </summary>
/// <remarks>
/// <para>
/// Every worker node runs it at once, with no leader and no lock: each trigger is one compare-and-set write against the
/// store's clock, so each due instant gets at most one occurrence however many nodes poll. It runs right away, and then
/// at the next due instant its passes know of, waiting at most PollInterval: so a schedule faster than PollInterval
/// gets a pass for each instant once this node has triggered it, and passes do not drift past their instants by their
/// own time. It runs again at once after a full batch or a write that lost, up to <see cref="MaxPassesAtOnce"/> passes
/// in a row, and then waits PollInterval. The node's clock only paces it; whether a job is due is the store's decision.
/// </para>
/// <para>
/// A node that has not triggered a job, because another node won its writes or it was added or resumed between passes,
/// does not know its next run, and finds it at its next poll, up to PollInterval late. Nor does a node that wakes for an
/// instant and finds it not due yet, because the store's clock runs behind the node's, until the next poll.
/// </para>
/// <para>
/// A pass that fails is retried at the next poll; a trigger whose write failed changed nothing. While the store keeps
/// failing, only the first failure and then one a minute are warnings, so an outage does not flood the log.
/// </para>
/// </remarks>
internal sealed class RecurringTriggerDuty(
    IOptions<BellhopOptions> options,
    RecurringTrigger trigger,
    TimeProvider time,
    ILogger<RecurringTriggerDuty> logger) : IDisposable
{
    /// <summary>
    /// How many passes in a row run at once, without waiting PollInterval, so a store whose writes keep losing cannot
    /// keep the node busy. A pass that waits for an instant that has already come also runs at once, but it is not
    /// counted: each such pass moves a job past an instant, so passes back to back mean the node is behind its schedules.
    /// </summary>
    public const int MaxPassesAtOnce = 10;

    private StopSignal? _stopping;
    private Task? _loop;

    /// <summary>Whether the duty is running, or not started yet: false once its loop has ended or faulted.</summary>
    public bool IsAlive => Volatile.Read(ref _loop) is not { IsCompleted: true };

    public void Start(IJobStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (_loop is not null)
        {
            return;
        }

        var stopping = _stopping = new StopSignal();
        _loop = Task.Run(() => RunAsync(store, stopping.Token), CancellationToken.None);
    }

    /// <summary>
    /// Stops the duty and waits for the pass in progress, if any, to end. A second stop, made while the first is still
    /// waiting, waits for the same pass.
    /// </summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _loop) is not { } loop || Volatile.Read(ref _stopping) is not { } stopping)
        {
            return;
        }

        await stopping.SignalAsync().ConfigureAwait(false);
        await loop.WaitAsync(ct).ConfigureAwait(false);
        Ended(loop, stopping);
    }

    /// <summary>Ends a duty the host disposes without stopping it first, or while a stop is still running.</summary>
    public void Dispose() => Volatile.Read(ref _stopping)?.Dispose();

    // Only the first stop to see the loop end clears it, so a later start runs a new loop.
    private void Ended(Task loop, StopSignal stopping)
    {
        if (Interlocked.CompareExchange(ref _loop, null, loop) == loop)
        {
            Interlocked.CompareExchange(ref _stopping, null, stopping);
            stopping.Dispose();
        }
    }

    private async Task RunAsync(IJobStore store, CancellationToken stopping)
    {
        var interval = options.Value.PollInterval;
        var failures = new FailureStreak(time);
        var passesAtOnce = 0;
        while (!stopping.IsCancellationRequested)
        {
            var pass = new TriggerPass(RunAgain: false, NextDueAt: null);
            try
            {
                pass = await trigger.TriggerDueAsync(store, stopping).ConfigureAwait(false);
                if (failures.Succeeded() is > 0 and var failedPasses)
                {
                    BellhopLog.RecurringTriggerRecovered(logger, failedPasses);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (failures.Failed())
                {
                    BellhopLog.RecurringTriggerFailed(logger, failures.Count, interval, exception);
                }
                else
                {
                    BellhopLog.RecurringTriggerStillFailing(logger, failures.Count, interval, exception);
                }
            }

            if (pass.RunAgain && ++passesAtOnce < MaxPassesAtOnce)
            {
                continue;
            }

            // A failed pass has no next due instant, so it waits PollInterval.
            var wait = passesAtOnce >= MaxPassesAtOnce ? interval : WaitFor(pass.NextDueAt, interval);
            passesAtOnce = 0;
            try
            {
                await Task.Delay(wait, time, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>
    /// How long to wait for the next due instant, at most PollInterval. One already past runs the next pass at once,
    /// which cannot spin: that pass moves the job past it.
    /// </summary>
    private TimeSpan WaitFor(DateTimeOffset? nextDueAt, TimeSpan interval)
    {
        if (nextDueAt is not { } at)
        {
            return interval;
        }

        var until = (at - time.GetUtcNow()).Ticks;
        if (until <= 0)
        {
            return TimeSpan.Zero;
        }

        // Timers count whole milliseconds, truncated, so one can fire up to a millisecond early: the wait is rounded up
        // and one more added, as a pass that woke before the instant would find nothing due.
        const long Millisecond = TimeSpan.TicksPerMillisecond;
        return TimeSpan.FromTicks(Math.Min((((until + Millisecond - 1) / Millisecond) + 1) * Millisecond, interval.Ticks));
    }
}
