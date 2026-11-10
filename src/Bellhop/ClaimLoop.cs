using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop;

/// <summary>
/// The worker's claim loop: it claims the next job it has a handler for while it holds fewer claims than its
/// concurrency limit, runs each as an async task, renews each lease every LeaseDuration / 3 and marks the job succeeded
/// when its handler returns, raising OnStarted and OnSucceeded after those writes. Only the worker runs it, so a node
/// without AddWorker never claims.
/// </summary>
/// <remarks>
/// <para>
/// A slot is taken before each claim and given back only once the job no longer holds a lease of this node in the store:
/// after it was marked succeeded, or once its lease has run out by the node's reckoning. So the store never shows the
/// node holding more claims than its limit. An idle node, and one whose claims fail, asks again after PollInterval.
/// </para>
/// <para>
/// The lease's end is reckoned on the node's clock from the moment the claim answered and each renewal answered, failed
/// or was cancelled, since a renewal whose answer was lost may still have been applied. That moment is no earlier than
/// the store's time of the write, so the node never gives back a run's slot before the store's lease has ended. A claim
/// whose answer was lost is the exception: no run holds its token, so its slot comes back at once and the job is left
/// to its lease.
/// </para>
/// </remarks>
internal sealed class ClaimLoop(
    IOptions<BellhopOptions> options,
    JobRegistry jobs,
    JobExecutor executor,
    JobEventDispatcher events,
    NodeIdentity node,
    TimeProvider time,
    ILogger<ClaimLoop> logger) : IDisposable
{
    private readonly object _gate = new();
    private readonly HashSet<Task> _executions = [];
    private CancellationTokenSource? _stopping;
    private SemaphoreSlim? _slots;
    private Task? _loop;

    /// <summary>
    /// Starts claiming from <paramref name="queues"/>, at most <paramref name="limit"/> jobs at once. A node with no job
    /// it could run starts nothing.
    /// </summary>
    public void Start(IJobStore store, IReadOnlyList<string> queues, int limit)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (_loop is not null)
        {
            return;
        }

        // A name no store can keep was never stored, so leaving it out of the claim loses nothing.
        var names = jobs.Registrations
            .SelectMany(r => r.StoredNames)
            .Where(name => NewJob.FindIdentifierProblem(name, NewJob.MaxNameLength) is null)
            .ToList();
        if (names.Count == 0)
        {
            BellhopLog.NothingToClaim(logger);
            return;
        }

        var claim = new JobClaim(node.Id, queues, names, options.Value.LeaseDuration);
        _slots = new SemaphoreSlim(limit, limit);
        _stopping = new CancellationTokenSource();
        var slots = _slots;
        var stopping = _stopping.Token;
        _loop = Task.Run(() => RunAsync(store, claim, slots, stopping), CancellationToken.None);
    }

    /// <summary>
    /// Stops claiming and waits for the jobs it is running to end, as long as <paramref name="ct"/> allows; jobs still
    /// running then are logged and left to finish on their own.
    /// </summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (_loop is null || _stopping is null)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await _loop.WaitAsync(ct).ConfigureAwait(false);

        Task[] running;
        lock (_gate)
        {
            running = [.. _executions];
        }

        try
        {
            await Task.WhenAll(running).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            int still;
            lock (_gate)
            {
                still = _executions.Count;
            }

            BellhopLog.WorkerStoppedWithRunningJobs(logger, still);
            return;
        }

        _stopping.Dispose();
        _slots?.Dispose();
        _loop = null;
        _stopping = null;
        _slots = null;
    }

    /// <summary>Ends a loop the host disposes without stopping it first.</summary>
    public void Dispose() => _stopping?.Cancel();

    private async Task RunAsync(IJobStore store, JobClaim claim, SemaphoreSlim slots, CancellationToken stopping)
    {
        var interval = options.Value.PollInterval;
        var failures = new FailureStreak(time);
        while (true)
        {
            try
            {
                await slots.WaitAsync(stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }

            ClaimedJob? claimed = null;
            try
            {
                claimed = await store.ClaimJobAsync(claim, stopping).ConfigureAwait(false);
                if (failures.Succeeded() is > 0 and var failedPasses)
                {
                    BellhopLog.ClaimRecovered(logger, failedPasses);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                slots.Release();
                return;
            }
            catch (Exception exception)
            {
                if (failures.Failed())
                {
                    BellhopLog.ClaimFailed(logger, failures.Count, interval, exception);
                }
                else
                {
                    BellhopLog.ClaimStillFailing(logger, failures.Count, interval, exception);
                }
            }

            if (claimed is null)
            {
                slots.Release();
                try
                {
                    await Task.Delay(interval, time, stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            var lease = new LeaseReckoning(time, claim.LeaseDuration);
            Track(Task.Run(() => RunJobAsync(store, claimed, lease, slots, stopping), CancellationToken.None));
        }
    }

    private void Track(Task execution)
    {
        lock (_gate)
        {
            _executions.Add(execution);
        }

        // Runs at once when the execution has already ended.
        _ = execution.ContinueWith(
            ended =>
            {
                lock (_gate)
                {
                    _executions.Remove(ended);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Runs one claimed job to its end. Never throws: every failure is logged with the job's id.</summary>
    private async Task RunJobAsync(IJobStore store, ClaimedJob claimed, LeaseReckoning lease, SemaphoreSlim slots, CancellationToken stopping)
    {
        var job = claimed.Job;
        try
        {
            BellhopLog.JobClaimed(logger, job.Id, job.Name, job.Attempt, job.LeaseExpiresAt);

            ExecutionOutcome outcome;
            using (var heartbeatStop = new CancellationTokenSource())
            {
                var heartbeat = HeartbeatAsync(store, claimed, lease, heartbeatStop.Token);
                try
                {
                    // After the heartbeat started, so a slow observer cannot let the lease run out.
                    await events.StartedAsync(EventOf(job), stopping).ConfigureAwait(false);

                    // No token is cancelled for the handler yet: stopping a node lets its handlers finish.
                    outcome = await executor.ExecuteAsync(job, CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    await heartbeatStop.CancelAsync().ConfigureAwait(false);
                    await heartbeat.ConfigureAwait(false);
                }
            }

            if (outcome.Failure is not { } failure)
            {
                await CompleteAsync(store, claimed, outcome.Parameters, lease, stopping).ConfigureAwait(false);
                return;
            }

            BellhopLog.JobExecutionFailed(logger, job.Id, job.Name, job.Attempt, failure);
            await lease.WaitForEndAsync(stopping).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            BellhopLog.JobRunFailed(logger, job.Id, job.Name, exception);
        }
        finally
        {
            slots.Release();
        }
    }

    private async Task HeartbeatAsync(IJobStore store, ClaimedJob claimed, LeaseReckoning lease, CancellationToken stop)
    {
        var interval = lease.Duration / 3;
        var failing = false;
        while (true)
        {
            try
            {
                await Task.Delay(interval, time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            DateTimeOffset? renewed;
            try
            {
                renewed = await store.RenewLeaseAsync(claimed.Job.Id, claimed.LeaseToken, lease.Duration, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // A renewal cancelled after it was sent may have been applied.
                lease.Renewed();
                return;
            }
            catch (Exception exception)
            {
                // A renewal whose answer was lost may have been applied.
                lease.Renewed();
                if (failing)
                {
                    BellhopLog.LeaseRenewalStillFailing(logger, claimed.Job.Id, interval, exception);
                }
                else
                {
                    BellhopLog.LeaseRenewalFailed(logger, claimed.Job.Id, interval, exception);
                }

                failing = true;
                continue;
            }

            if (renewed is not { } expiresAt)
            {
                BellhopLog.LeaseRenewalRefused(logger, claimed.Job.Id);
                return;
            }

            lease.Renewed();
            if (failing)
            {
                BellhopLog.LeaseRenewalRecovered(logger, claimed.Job.Id, expiresAt);
                failing = false;
            }
            else
            {
                BellhopLog.LeaseRenewed(logger, claimed.Job.Id, expiresAt);
            }
        }
    }

    /// <summary>
    /// Marks the job succeeded, with the parameters the run set, and then raises OnSucceeded. A write that fails is tried
    /// again every PollInterval, and once more when the lease ends by the node's reckoning, unless the worker is stopping;
    /// after that the job is left to its lease.
    /// </summary>
    private async Task CompleteAsync(
        IJobStore store, ClaimedJob claimed, IReadOnlyDictionary<string, string>? parameters, LeaseReckoning lease, CancellationToken stopping)
    {
        var job = claimed.Job;
        var interval = options.Value.PollInterval;
        for (var attempts = 1; ; attempts++)
        {
            bool? marked = null;
            try
            {
                // Not cancelled by stopping: a stopping node still records the jobs its handlers finished.
                marked = await store.MarkJobSucceededAsync(job.Id, claimed.LeaseToken, node.Id, parameters, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // Giving up any earlier would give the slot back while the store still shows this node's lease.
                if (stopping.IsCancellationRequested || lease.Remaining <= TimeSpan.Zero)
                {
                    BellhopLog.JobCompletionAbandoned(logger, job.Id, job.Name, attempts, exception);
                    return;
                }

                if (attempts == 1)
                {
                    BellhopLog.JobCompletionFailed(logger, job.Id, job.Name, interval, exception);
                }
                else
                {
                    BellhopLog.JobCompletionStillFailing(logger, job.Id, attempts, exception);
                }
            }

            if (marked is { } answered)
            {
                // Outside the try: a failed check is not a failed write, and is not tried again.
                if (answered || (attempts > 1 && await EarlierTryMarkedAsync(store, job).ConfigureAwait(false)))
                {
                    BellhopLog.JobSucceeded(logger, job.Id, job.Name, job.Attempt);
                    await events.SucceededAsync(EventOf(job), stopping).ConfigureAwait(false);
                }
                else
                {
                    BellhopLog.JobCompletionRefused(logger, job.Id, job.Name);
                }

                return;
            }

            // A PollInterval longer than what is left of the lease still leaves a last try when the lease ends.
            var remaining = lease.Remaining;
            var wait = remaining < interval ? remaining : interval;
            try
            {
                await Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, time, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                // One more try at once; if it fails too, the job is left to its lease.
            }
        }
    }

    private JobEvent EventOf(JobInfo job) =>
        new() { JobId = job.Id, JobName = job.Name, Queue = job.Queue, Attempt = job.Attempt, Node = node.Id };

    /// <summary>
    /// Whether an earlier try whose answer was lost had marked the job, since repeating that write is refused. The job
    /// must be succeeded at this run's attempt, which a later claim would have counted on, and by this node.
    /// </summary>
    private async Task<bool> EarlierTryMarkedAsync(IJobStore store, JobInfo job)
    {
        var current = await store.GetJobAsync(job.Id, CancellationToken.None).ConfigureAwait(false);
        if (current is not { State: JobState.Succeeded } || current.Attempt != job.Attempt)
        {
            return false;
        }

        var history = await store.GetJobHistoryAsync(job.Id, CancellationToken.None).ConfigureAwait(false);
        return history is [.., { Reason: JobTransitionReason.Succeeded } last] && last.Node == node.Id;
    }

    /// <summary>
    /// When a run's lease may end, by the node's clock, counted from the claim or the last renewal that answered or may
    /// have been applied.
    /// </summary>
    private sealed class LeaseReckoning(TimeProvider time, TimeSpan duration)
    {
        private long _since = time.GetTimestamp();

        public TimeSpan Duration => duration;

        public TimeSpan Remaining => duration - time.GetElapsedTime(Volatile.Read(ref _since));

        public void Renewed() => Volatile.Write(ref _since, time.GetTimestamp());

        /// <summary>Waits until the lease has ended, or the worker stops, after which it claims nothing more.</summary>
        public async Task WaitForEndAsync(CancellationToken stopping)
        {
            var remaining = Remaining;
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            try
            {
                await Task.Delay(remaining, time, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                // A stopping worker takes no new claim, so the slot can be given back early.
            }
        }
    }
}
