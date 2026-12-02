using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Nodes;

/// <summary>
/// The background duty that keeps this worker node's record in the store, marks jobs that no worker node can run as
/// Unroutable and keeps the stored recurring jobs in line with what running worker nodes declare. Only the worker runs
/// it, so a node without AddWorker publishes no heartbeat, marks nothing and reconciles nothing.
/// </summary>
/// <remarks>
/// <para>
/// Each pass records a heartbeat with the job names and aliases the node has handlers for and the recurring jobs it
/// declares, in code and in configuration as last applied. Then, and only after a heartbeat got through, it enqueues again a batch of the Unroutable jobs it can
/// run, runs the sweep and reconciles the recurring jobs, so the node never marks a job it could run itself, or
/// orphans a recurring job, from records that do not have its own yet. The heartbeat changes nothing but the
/// record, so however many jobs are parked, it stays cheap and the node stays alive. The store decides against its
/// own clock, in one atomic step each, so every worker node runs them with no leader.
/// </para>
/// <para>
/// A pass runs at once when the worker starts and then every LeaseDuration / 3, or NodeLostAfter / 3 when that is
/// shorter, so a node sends at least three heartbeats within NodeLostAfter. After each heartbeat that got through, the
/// pass compares the node's clock with the store's (<see cref="ClockSkewMonitor"/>). A pass that returned or marked a
/// full batch runs again at once. A node that stops sends no more heartbeats, so its record counts until NodeLostAfter
/// has passed; once its loop has ended it records that it stopped cleanly (<see cref="IJobStore.RecordNodeStoppedAsync"/>),
/// waiting at most <see cref="StoreCallLimit"/>, so a notification rule that watches nodes does not report it lost. A
/// record that fails is logged and never fails the stop.
/// </para>
/// <para>
/// A store that reconciles after a reset (<see cref="IReseedingStore"/>) learns of each pass that recorded the heartbeat
/// and reconciled the recurring jobs, which re-seeds what the node owns, so it can end its pause.
/// </para>
/// </remarks>
internal sealed class HeartbeatDuty(
    IOptions<BellhopOptions> options,
    JobRegistry jobs,
    NodeIdentity node,
    DeclaredRecurringJobs recurring,
    RecurringReconciler reconciler,
    ClockSkewMonitor skew,
    TimeProvider time,
    ILogger<HeartbeatDuty> logger) : IDisposable
{
    public const int BatchSize = 1000;

    /// <summary>The most job ids one JobsUnroutable warning names.</summary>
    public const int WarnedJobIds = 5;

    /// <summary>The longest the record of a clean stop may take: a slow store must not hold up the node's stop.</summary>
    public static readonly TimeSpan StoreCallLimit = TimeSpan.FromSeconds(5);

    private StopSignal? _stopping;
    private Task? _loop;
    private IJobStore? _store;

    /// <summary>Whether the duty is running, or not started yet: false once its loop has ended or faulted.</summary>
    public bool IsAlive => Volatile.Read(ref _loop) is not { IsCompleted: true };

    /// <summary>How often the node sends a heartbeat: LeaseDuration / 3, or NodeLostAfter / 3 when that is shorter.</summary>
    public static TimeSpan IntervalFor(BellhopOptions options)
    {
        var leaseHeartbeat = options.LeaseDuration / 3;
        var withinLoss = options.NodeLostAfter / 3;
        return leaseHeartbeat < withinLoss ? leaseHeartbeat : withinLoss;
    }

    public void Start(IJobStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (_loop is not null)
        {
            return;
        }

        var heartbeat = Heartbeat();
        _store = store;
        var stopping = _stopping = new StopSignal();
        _loop = Task.Run(() => RunAsync(store, heartbeat, stopping.Token), CancellationToken.None);
    }

    /// <summary>
    /// Stops the duty, waits for the pass in progress, if any, to end, and then records that the node stopped cleanly,
    /// waiting at most <see cref="StoreCallLimit"/> for the store. A second stop, made while the first is still waiting,
    /// waits for the same pass.
    /// </summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _loop) is not { } loop || Volatile.Read(ref _stopping) is not { } stopping)
        {
            return;
        }

        await stopping.SignalAsync().ConfigureAwait(false);
        await loop.WaitAsync(ct).ConfigureAwait(false);
        if (Ended(loop, stopping) && _store is { } store)
        {
            await RecordStoppedAsync(store, ct).ConfigureAwait(false);
        }
    }

    private NodeHeartbeat Heartbeat() => new(node.Id, jobs.HandledNames(), recurring.Hashes());

    /// <summary>Ends a duty the host disposes without stopping it first, or while a stop is still running.</summary>
    public void Dispose() => Volatile.Read(ref _stopping)?.Dispose();

    // Only the first stop to see the loop end clears it, so a later start runs a new loop.
    private bool Ended(Task loop, StopSignal stopping)
    {
        if (Interlocked.CompareExchange(ref _loop, null, loop) != loop)
        {
            return false;
        }

        Interlocked.CompareExchange(ref _stopping, null, stopping);
        stopping.Dispose();
        return true;
    }

    private async Task RecordStoppedAsync(IJobStore store, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(StoreCallLimit, time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            await store.RecordNodeStoppedAsync(node.Id, bounded.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The stop goes on: the node only risks being reported lost.
            BellhopLog.NodeStopNotRecorded(logger, options.Value.NodeLostAfter, exception);
        }
    }

    private async Task RunAsync(IJobStore store, NodeHeartbeat heartbeat, CancellationToken stopping)
    {
        var settings = options.Value;
        var interval = IntervalFor(settings);
        var heartbeatFailures = new FailureStreak(time);
        var returnFailures = new FailureStreak(time);
        var sweepFailures = new FailureStreak(time);
        var reconcileFailures = new FailureStreak(time);
        var declared = recurring.Declared;
        var reseeding = store as IReseedingStore;
        while (!stopping.IsCancellationRequested)
        {
            var recorded = false;
            var pass = reseeding?.ReseedPassStarting() ?? 0;

            // A reload of the configuration is applied before the heartbeat, as a start is, so the record publishes it at
            // once and no other node moves the job back meanwhile; one the store fails is applied at the next pass.
            try
            {
                await reconciler.ApplyConfigurationChangeAsync(store, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (reconcileFailures.Failed())
                {
                    BellhopLog.RecurringReconciliationFailed(logger, reconcileFailures.Count, interval, exception);
                }
                else
                {
                    BellhopLog.RecurringReconciliationStillFailing(logger, reconcileFailures.Count, interval, exception);
                }
            }

            try
            {
                if (!ReferenceEquals(declared, recurring.Declared))
                {
                    declared = recurring.Declared;
                    heartbeat = Heartbeat();
                }

                await store.RecordHeartbeatAsync(heartbeat, stopping).ConfigureAwait(false);
                recorded = true;
                if (heartbeatFailures.Succeeded() is > 0 and var failedHeartbeats)
                {
                    BellhopLog.NodeHeartbeatRecovered(logger, failedHeartbeats);
                }

                await skew.CheckAsync(store, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (heartbeatFailures.Failed())
                {
                    BellhopLog.NodeHeartbeatFailed(logger, heartbeatFailures.Count, interval, settings.NodeLostAfter, exception);
                }
                else
                {
                    BellhopLog.NodeHeartbeatStillFailing(logger, heartbeatFailures.Count, interval, exception);
                }
            }

            var fullBatch = false;
            if (recorded)
            {
                try
                {
                    fullBatch = await ReturnAsync(store, heartbeat, stopping).ConfigureAwait(false);
                    if (returnFailures.Succeeded() is > 0 and var failedReturns)
                    {
                        BellhopLog.UnroutableReturnRecovered(logger, failedReturns);
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    if (returnFailures.Failed())
                    {
                        BellhopLog.UnroutableReturnFailed(logger, returnFailures.Count, interval, exception);
                    }
                    else
                    {
                        BellhopLog.UnroutableReturnStillFailing(logger, returnFailures.Count, interval, exception);
                    }
                }

                try
                {
                    fullBatch |= await SweepAsync(store, settings, stopping).ConfigureAwait(false);
                    if (sweepFailures.Succeeded() is > 0 and var failedSweeps)
                    {
                        BellhopLog.UnroutableSweepRecovered(logger, failedSweeps);
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    if (sweepFailures.Failed())
                    {
                        BellhopLog.UnroutableSweepFailed(logger, sweepFailures.Count, interval, exception);
                    }
                    else
                    {
                        BellhopLog.UnroutableSweepStillFailing(logger, sweepFailures.Count, interval, exception);
                    }
                }

                try
                {
                    await reconciler.ReconcilePassAsync(store, stopping).ConfigureAwait(false);
                    reseeding?.Reseeded(pass);
                    if (reconcileFailures.Succeeded() is > 0 and var failedReconciles)
                    {
                        BellhopLog.RecurringReconciliationRecovered(logger, failedReconciles);
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    // Every other job was reconciled; the jobs left behind stay so, and must not hold a reconciling store
                    // paused for good.
                    if (exception is RecurringJobsLeftException)
                    {
                        reseeding?.Reseeded(pass);
                    }

                    if (reconcileFailures.Failed())
                    {
                        BellhopLog.RecurringReconciliationFailed(logger, reconcileFailures.Count, interval, exception);
                    }
                    else
                    {
                        BellhopLog.RecurringReconciliationStillFailing(logger, reconcileFailures.Count, interval, exception);
                    }
                }
            }

            if (fullBatch)
            {
                continue;
            }

            try
            {
                await Task.Delay(interval, time, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <returns>Whether a full batch was returned, so more jobs may qualify now.</returns>
    private async Task<bool> ReturnAsync(IJobStore store, NodeHeartbeat heartbeat, CancellationToken stopping)
    {
        var returned = await store.ReturnUnroutableJobsAsync(heartbeat, BatchSize, stopping).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from ReturnUnroutableJobsAsync; it must return the jobs it enqueued again.");
        if (returned.Count > 0)
        {
            BellhopLog.UnroutableJobsReturned(logger, returned.Count);
        }

        return returned.Count >= BatchSize;
    }

    /// <returns>Whether a full batch was marked, so more jobs may qualify now.</returns>
    private async Task<bool> SweepAsync(IJobStore store, BellhopOptions settings, CancellationToken stopping)
    {
        var marked = await store.MarkUnroutableJobsAsync(settings.UnroutableAfter, settings.NodeLostAfter, BatchSize, node.Id, stopping)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from MarkUnroutableJobsAsync; it must return the jobs it marked.");
        // One warning per name and queue, so a burst under one misspelt name is one line, not one per job.
        foreach (var group in marked.GroupBy(job => (job.Name, job.Queue)))
        {
            var ids = string.Join(", ", group.Take(WarnedJobIds).Select(job => job.Id.Value));
            BellhopLog.JobsUnroutable(logger, group.Count(), group.Key.Name, group.Key.Queue, settings.UnroutableAfter, WarnedJobIds, ids);
            foreach (var job in group)
            {
                BellhopLog.JobUnroutable(logger, job.Id, job.Name, job.Queue, settings.UnroutableAfter);
            }
        }

        return marked.Count >= BatchSize;
    }
}
