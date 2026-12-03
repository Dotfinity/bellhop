using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Storage;
using Bellhop.Telemetry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Nodes;

/// <summary>
/// The background duty that removes succeeded, cancelled and dead-lettered jobs once their state's retention has
/// passed, with their history, parameters, captured logs and tags; finished batches once every member still stored is
/// past its retention, with those members; the records of missed recurring instants once RetentionDeadLettered has
/// passed since they were written; and node metrics samples taken more than NodeSampleRetention ago, so the store stays
/// bounded. Only the worker runs it, so a node without AddWorker
/// removes nothing.
/// </summary>
/// <remarks>
/// <para>
/// Every worker node runs it at once, with no leader and no cleanup lease: the store checks and removes each job in
/// one atomic step against its own clock, so each expired job is removed, and logged, exactly once, by the node that
/// removed it. The maintenance pause does not stop it, since removing a job claims nothing.
/// </para>
/// <para>
/// It runs right away and then every <see cref="Interval"/>. A run removes at most <see cref="BatchSize"/> jobs per store
/// call and, after a full batch, waits <see cref="BatchPause"/> before the next, so a backlog is worked off without a
/// burst of I/O. A removal call is not cancelled when the worker stops, so the node logs every job the store removed;
/// stopping takes effect between batches.
/// </para>
/// <para>
/// Batches are removed after the jobs, whole, with as many members per store call as jobs, and a pause of
/// <see cref="BatchPause"/> after every call that removed one, until a call removes none. Each dead letter removed, alone or with its batch, is logged at Information with its id and name, each
/// other job at Debug, each batch at Information, and each run that removed jobs, also one that failed or was stopped
/// part-way, once at Information with the counts. The continuations a removal cancelled are reported as their parent's
/// outcome reports them. A failed run is a warning with the failed runs in a row; runs are a minute apart, so an outage
/// does not flood the log.
/// </para>
/// </remarks>
internal sealed class RetentionCleanupDuty(
    IOptions<BellhopOptions> options,
    BellhopMetrics metrics,
    NodeIdentity node,
    TimeProvider time,
    ContinuationReporter continuations,
    ILogger<RetentionCleanupDuty> logger) : IDisposable
{
    /// <summary>The most jobs one store call removes: CleanupBatchSize.</summary>
    public const int BatchSize = 500;

    /// <summary>How long a run waits after it ends before the next one starts.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>How long a run waits after a full batch before it asks for the next.</summary>
    public static readonly TimeSpan BatchPause = TimeSpan.FromSeconds(1);

    private StopSignal? _stopping;
    private Task? _loop;

    // What the run in progress has removed, for its log entries. Only the loop touches them.
    private int _succeeded;
    private int _cancelled;
    private int _deadLettered;
    private int _batches;

    /// <summary>Whether the duty is running, or not started yet: false once its loop has ended or faulted.</summary>
    public bool IsAlive => Volatile.Read(ref _loop) is not { IsCompleted: true };

    private int Removed => _succeeded + _cancelled + _deadLettered;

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
    /// Stops the duty and waits for the store call in progress, if any, to end. A second stop, made while the first is
    /// still waiting, waits for the same call.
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
        var failedRuns = 0;
        while (!stopping.IsCancellationRequested)
        {
            (_succeeded, _cancelled, _deadLettered, _batches) = (0, 0, 0, 0);
            try
            {
                await CleanUpAsync(store, stopping).ConfigureAwait(false);
                if (failedRuns > 0)
                {
                    BellhopLog.RetentionCleanupRecovered(logger, failedRuns);
                    failedRuns = 0;
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                BellhopLog.RetentionCleanupFailed(logger, ++failedRuns, Interval, Removed, exception);
            }

            try
            {
                await Task.Delay(Interval, time, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task CleanUpAsync(IJobStore store, CancellationToken stopping)
    {
        var settings = options.Value;
        try
        {
            await RemoveExpiredJobsAsync(store, settings, stopping).ConfigureAwait(false);
            await RemoveExpiredBatchesAsync(store, settings, stopping).ConfigureAwait(false);
        }
        finally
        {
            // Also for a run that failed or was stopped part-way, so its removals are counted at Information too.
            if (Removed > 0)
            {
                BellhopLog.RetentionCleanupRan(logger, _succeeded, _cancelled, _deadLettered, _batches);
            }
        }

        await RemoveMissesAsync(store, settings, stopping).ConfigureAwait(false);
        await RemoveNodeSamplesAsync(store, settings, stopping).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes the node metrics samples taken more than NodeSampleRetention ago, in batches. A sample's time is its
    /// node's clock, so the age is judged by this node's clock, not the store's.
    /// </summary>
    private async Task RemoveNodeSamplesAsync(IJobStore store, BellhopOptions settings, CancellationToken stopping)
    {
        var before = time.GetUtcNow() - settings.NodeSampleRetention;
        var removed = 0;
        try
        {
            while (true)
            {
                // Not cancelled by stopping, as for the misses, so a batch the store removed is always counted.
                var batch = await store.RemoveNodeSamplesAsync(before, BatchSize, CancellationToken.None).ConfigureAwait(false);
                removed += batch;
                if (batch < BatchSize)
                {
                    break;
                }

                await Task.Delay(BatchPause, time, stopping).ConfigureAwait(false);
            }
        }
        finally
        {
            if (removed > 0)
            {
                BellhopLog.NodeSamplesRemoved(logger, removed, settings.NodeSampleRetention);
            }
        }
    }

    /// <summary>Removes the records of missed recurring instants kept as long as dead letters, in batches.</summary>
    private async Task RemoveMissesAsync(IJobStore store, BellhopOptions settings, CancellationToken stopping)
    {
        var removed = 0;
        try
        {
            while (true)
            {
                // Not cancelled by stopping, as for the jobs, so a batch the store removed is always counted.
                var batch = await store.RemoveExpiredRecurringMissesAsync(settings.RetentionDeadLettered, BatchSize, CancellationToken.None)
                    .ConfigureAwait(false);
                removed += batch;
                if (batch < BatchSize)
                {
                    break;
                }

                await Task.Delay(BatchPause, time, stopping).ConfigureAwait(false);
            }
        }
        finally
        {
            if (removed > 0)
            {
                BellhopLog.RecurringMissesRemoved(logger, removed, settings.RetentionDeadLettered);
            }
        }
    }

    private async Task RemoveExpiredJobsAsync(IJobStore store, BellhopOptions settings, CancellationToken stopping)
    {
        while (true)
        {
            // Not cancelled by stopping: once the store has removed jobs, the node must learn which, to log them, and no
            // later run sees them again.
            var removal = await store.RemoveExpiredJobsAsync(
                    settings.RetentionSucceeded, settings.RetentionCancelled, settings.RetentionDeadLettered, BatchSize, node.Id,
                    CancellationToken.None)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned no answer from RemoveExpiredJobsAsync; it must return the jobs it removed.");
            _batches++;
            var removed = removal.Jobs;
            var unfinished = removed.Where(job => !Log(job, settings)).ToList();
            await continuations.ReportAsync(removal.Continuations, stopping).ConfigureAwait(false);
            ThrowIfUnfinished(store, nameof(IJobStore.RemoveExpiredJobsAsync), unfinished);
            if (removed.Count < BatchSize)
            {
                break;
            }

            await Task.Delay(BatchPause, time, stopping).ConfigureAwait(false);
        }
    }

    private async Task RemoveExpiredBatchesAsync(IJobStore store, BellhopOptions settings, CancellationToken stopping)
    {
        while (true)
        {
            // Not cancelled by stopping, as for the jobs.
            var removals = await store.RemoveExpiredBatchesAsync(
                    settings.RetentionSucceeded, settings.RetentionCancelled, settings.RetentionDeadLettered, BatchSize, node.Id,
                    CancellationToken.None)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned no list from RemoveExpiredBatchesAsync; it must return the batches it removed.");
            if (removals.Count == 0)
            {
                break;
            }

            _batches++;
            var unfinished = new List<JobInfo>();
            foreach (var removal in removals)
            {
                unfinished.AddRange(removal.Members.Where(job => !Log(job, settings)));
                BellhopLog.BatchRemoved(logger, removal.Batch.Id, removal.Batch.Name, removal.Batch.State, removal.Members.Count, node.Id);
                await continuations.ReportAsync(removal.Continuations, stopping).ConfigureAwait(false);
            }

            ThrowIfUnfinished(store, nameof(IJobStore.RemoveExpiredBatchesAsync), unfinished);

            // After every call that removed something, full or not: a call stops at a batch that does not fit, so one
            // that is not full does not mean the backlog is done, and only an empty call ends the run.
            await Task.Delay(BatchPause, time, stopping).ConfigureAwait(false);
        }
    }

    private static void ThrowIfUnfinished(IJobStore store, string member, List<JobInfo> unfinished)
    {
        if (unfinished.Count > 0)
        {
            throw new InvalidOperationException(
                $"The store {store.GetType().FullName} removed jobs that were not finished from {member}: " +
                string.Join(", ", unfinished.Select(job => $"{job.Id} ({job.State})")) +
                ". It must remove only succeeded, cancelled and dead-lettered jobs.");
        }
    }

    /// <returns>False, logging nothing, for a job in a state retention never removes.</returns>
    private bool Log(JobInfo job, BellhopOptions settings)
    {
        switch (job.State)
        {
            case JobState.DeadLettered:
                _deadLettered++;
                BellhopLog.RetentionDeadLetterRemoved(logger, job.Id, job.Name, node.Id, settings.RetentionDeadLettered);
                break;
            case JobState.Cancelled:
                _cancelled++;
                BellhopLog.RetentionJobRemoved(logger, job.Id, job.Name, job.State, node.Id, settings.RetentionCancelled);
                break;
            case JobState.Succeeded:
                _succeeded++;
                BellhopLog.RetentionJobRemoved(logger, job.Id, job.Name, job.State, node.Id, settings.RetentionSucceeded);
                break;
            default:
                return false;
        }

        metrics.Removed(job);
        return true;
    }
}
