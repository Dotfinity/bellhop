using Bellhop.Health;
using Bellhop.Logging;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Nodes;

/// <summary>
/// The background duty that moves due scheduled and failed jobs to enqueued, and starts the recurring jobs' waiting
/// occurrences whose turn has come. Only the worker runs it, so a node without AddWorker promotes nothing.
/// </summary>
/// <remarks>
/// <para>
/// Every worker node runs it at once, with no leader: the store moves each due job, and starts each waiting
/// occurrence, in one atomic step against its own clock, so each is promoted or started exactly once. It runs right
/// away, and again at once after a full batch. Otherwise it runs again at the next due time the store reported within a
/// PollInterval of the pass, no sooner than <see cref="MinimumWait"/> after it and at most a PollInterval after it. A
/// job scheduled after a pass, for a time before that wait ends, is found by the next pass, up to a PollInterval late.
/// The node's clock only paces it; whether a job is due is the store's decision.
/// </para>
/// <para>
/// The waiting occurrences are paced apart, as due times do not concern them: they are started on the first pass, on a
/// pass after a whole PollInterval's wait, once a PollInterval has passed since they were last started, and again at
/// once after a full batch. An idle node so makes one call of each per PollInterval.
/// </para>
/// <para>
/// The two steps fail apart: a failing promotion does not hold back waiting occurrences, nor the other way round, and
/// only promotion is reported to <see cref="HealthSignals"/>. While the store keeps failing, only the first failure of
/// each and then one a minute are warnings, so an outage does not flood the log.
/// </para>
/// </remarks>
internal sealed class PromotionDuty(
    IOptions<BellhopOptions> options,
    HealthSignals health,
    NodeIdentity node,
    RecurringOccurrences occurrences,
    TimeProvider time,
    ILogger<PromotionDuty> logger) : IDisposable
{
    public const int BatchSize = 1000;

    public static readonly TimeSpan RepeatedWarningInterval = FailureStreak.RepeatedWarningInterval;

    // Due times are per job and unbounded, so without a floor dense ones would make a node pass far more often than once
    // per PollInterval. This bounds it to 20 passes a second per node, well inside a 100 ms median lag; a shorter
    // PollInterval is the floor instead.
    public static readonly TimeSpan MinimumWait = TimeSpan.FromMilliseconds(50);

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
        var floor = interval < MinimumWait ? interval : MinimumWait;
        var failures = new FailureStreak(time);
        var occurrenceFailures = new FailureStreak(time);
        TimeSpan? waited = null;
        var occurrencesStartedAt = 0L;
        var occurrencesFull = false;
        while (!stopping.IsCancellationRequested)
        {
            var fullBatch = false;
            TimeSpan? nextDueIn = null;
            try
            {
                var promotion = await PromoteAsync(store, interval, stopping).ConfigureAwait(false);
                fullBatch = promotion.Promoted.Count >= BatchSize;
                nextDueIn = promotion.NextDueIn;
                health.Promotion.PassSucceeded();
                if (failures.Succeeded() is > 0 and var failedPasses)
                {
                    BellhopLog.PromotionRecovered(logger, failedPasses);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                health.Promotion.PassFailed();
                if (failures.Failed())
                {
                    BellhopLog.PromotionFailed(logger, failures.Count, interval, exception);
                }
                else
                {
                    BellhopLog.PromotionStillFailing(logger, failures.Count, interval, exception);
                }
            }

            // A whole PollInterval's wait is enough on its own: an idle node's timer may fire a little before the
            // clock shows a PollInterval since the last start.
            if (waited is not { } previousWait || previousWait >= interval || occurrencesFull
                || time.GetElapsedTime(occurrencesStartedAt) >= interval)
            {
                // A failed step counts as run, so a failing store is called no more often than a working one.
                occurrencesStartedAt = time.GetTimestamp();
                occurrencesFull = false;
                try
                {
                    occurrencesFull = await occurrences.StartWaitingAsync(store, stopping).ConfigureAwait(false) >= RecurringOccurrences.BatchSize;
                    fullBatch |= occurrencesFull;
                    if (occurrenceFailures.Succeeded() is > 0 and var failedPasses)
                    {
                        BellhopLog.WaitingOccurrencesRecovered(logger, failedPasses);
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    if (occurrenceFailures.Failed())
                    {
                        BellhopLog.WaitingOccurrencesStartFailed(logger, occurrenceFailures.Count, interval, exception);
                    }
                    else
                    {
                        BellhopLog.WaitingOccurrencesStillFailing(logger, occurrenceFailures.Count, interval, exception);
                    }
                }
            }

            if (fullBatch)
            {
                waited = TimeSpan.Zero;
                continue;
            }

            try
            {
                var wait = DueWait.For(nextDueIn, interval);
                waited = wait < floor ? floor : wait;
                await Task.Delay(waited.Value, time, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>Promotes one batch, looking a PollInterval ahead for the next due job.</summary>
    private async Task<JobPromotion> PromoteAsync(IJobStore store, TimeSpan interval, CancellationToken stopping)
    {
        var promotion = await store.PromoteDueJobsAsync(BatchSize, interval, node.Id, stopping).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no result from PromoteDueJobsAsync; it must return the jobs it moved.");
        if (promotion.Promoted.Count > 0)
        {
            BellhopLog.JobsPromoted(logger, promotion.Promoted.Count);
        }

        return promotion;
    }
}
