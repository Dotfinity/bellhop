using Bellhop.Events;
using Bellhop.Health;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Execution;

/// <summary>
/// The worker's claim loop: it claims the next job it has a handler for while it holds fewer claims than its
/// concurrency limit, runs each as an async task, renews each lease every LeaseDuration / 3, and marks the job succeeded
/// when its handler returns, or failed or dead-lettered when it threw or timed out, raising OnStarted, OnSucceeded,
/// OnFailed or OnDeadLettered after those writes. Only the worker runs it, so a node without AddWorker never claims.
/// </summary>
/// <remarks>
/// <para>
/// A slot is taken before each claim and given back only once the job no longer holds a lease of this node in the store:
/// after its outcome was written, or once its lease has run out by the node's reckoning. So the store never shows the
/// node holding more claims than its limit. An idle node, and one whose claims fail, asks again after PollInterval.
/// </para>
/// <para>
/// The lease's end is reckoned on the node's clock from the moment the claim answered and each renewal answered, failed
/// or was cancelled, since a renewal whose answer was lost may still have been applied. That moment is no earlier than
/// the store's time of the write, so the node never gives back a run's slot before the store's lease has ended. A claim
/// whose answer was lost is the exception: no run holds its token, so its slot comes back at once and the job is left
/// to its lease.
/// </para>
/// <para>
/// A run's timeout is counted from its claim. A handler still running TimeoutGracePeriod after the timeout signalled its
/// token is abandoned: the attempt fails with reason Timeout and its slot comes back, while the handler runs on in the
/// process, outside the limit, and whatever it returns or throws is ignored.
/// </para>
/// </remarks>
internal sealed class ClaimLoop(
    IOptions<BellhopOptions> options,
    JobRegistry jobs,
    JobExecutor executor,
    RetryDecider retries,
    JobEventDispatcher events,
    HealthSignals health,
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
    /// Whether the loop is claiming, or was never needed: false once it has ended or faulted. A node with no job it could
    /// run starts no loop, and is not stalled for lacking one.
    /// </summary>
    public bool IsAlive => Volatile.Read(ref _loop) is not { IsCompleted: true };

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

        var names = jobs.HandledNames();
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
                health.Claims.PassSucceeded();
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
                health.Claims.PassFailed();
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

            var lease = new LeaseReckoning(time, claim.LeaseDuration, claimed.Job.Id, logger);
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

            // Counted from the claim, so the attempt's time includes its OnStarted observers.
            using var timeout = new RunTimeout(TimeoutOf(job), options.Value.TimeoutGracePeriod, time);
            ExecutionOutcome outcome;
            (Exception Exception, RetryVerdict Verdict)? failed = null;
            using (var heartbeatStop = new CancellationTokenSource())
            {
                var heartbeat = HeartbeatAsync(store, claimed, lease, heartbeatStop.Token);
                try
                {
                    // After the heartbeat started, so a slow observer cannot let the lease run out.
                    await events.StartedAsync(EventOf(job), stopping).ConfigureAwait(false);

                    // Only the timeout signals the handler's token: stopping a node lets its handlers finish.
                    (outcome, var timedOut) = await ExecuteAsync(job, lease, timeout).ConfigureAwait(false);
                    if (outcome.Failure is { } thrown)
                    {
                        if (!timedOut)
                        {
                            BellhopLog.JobExecutionFailed(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, thrown);
                        }

                        // A timed-out attempt is an ordinary failed attempt, so it counts toward the failure rate too.
                        health.AttemptFailed();

                        // Still under the heartbeat, so a slow retry policy cannot let the lease run out.
                        var verdict = await retries.DecideAsync(job, thrown).ConfigureAwait(false);
                        failed = (thrown, timedOut ? verdict with { Reason = JobTransitionReason.Timeout } : verdict);
                    }
                }
                finally
                {
                    await heartbeatStop.CancelAsync().ConfigureAwait(false);
                    await heartbeat.ConfigureAwait(false);
                }
            }

            if (failed is { } attempt)
            {
                await FailAsync(store, claimed, attempt.Exception, attempt.Verdict, outcome.Parameters, lease, stopping).ConfigureAwait(false);
            }
            else
            {
                await SucceedAsync(store, claimed, outcome.Parameters, lease, stopping).ConfigureAwait(false);
            }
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

    /// <summary>
    /// Runs the job's middleware and handler with the timeout's token. A run still going when the timeout signals it
    /// gets the grace period to end, and one still going after that is abandoned to run on in the process. A run that is
    /// abandoned, or throws OperationCanceledException after the signal, timed out: its failure is a
    /// <see cref="TimeoutException"/> that says so, holding the OperationCanceledException when there is one.
    /// </summary>
    private async Task<(ExecutionOutcome Outcome, bool TimedOut)> ExecuteAsync(JobInfo job, LeaseReckoning lease, RunTimeout timeout)
    {
        // On a thread of its own, so a handler that blocks without awaiting can still be abandoned.
        var execution = Task.Run(() => executor.ExecuteAsync(job, lease.ReportProgressAsync, timeout.Token), CancellationToken.None);
        var ended = await timeout.WaitAsync(
            execution,
            () => BellhopLog.JobTimeoutSignalled(logger, job.Id, job.Name, job.Attempt, timeout.Timeout, timeout.GracePeriod)).ConfigureAwait(false);
        if (!ended)
        {
            BellhopLog.HandlerAbandoned(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, timeout.GracePeriod, node.Id);
            var abandoned = new TimeoutException(
                $"Job {job.Id} ran longer than its timeout of {JobTimeout.Format(timeout.Timeout)}, and its handler was still " +
                $"running {JobTimeout.Format(timeout.GracePeriod)} after its cancellation token was signalled, so it was abandoned.");
            return (new ExecutionOutcome(abandoned, Parameters: null), true);
        }

        var outcome = await execution.ConfigureAwait(false);
        if (timeout.IsSignalled && outcome.Failure is OperationCanceledException canceled)
        {
            BellhopLog.JobTimedOut(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, canceled);
            var timedOut = new TimeoutException(
                $"Job {job.Id} ran longer than its timeout of {JobTimeout.Format(timeout.Timeout)}, and its handler threw " +
                "OperationCanceledException after its cancellation token was signalled.",
                canceled);
            return (outcome with { Failure = timedOut }, true);
        }

        return (outcome, false);
    }

    /// <summary>The job's stored timeout, or DefaultJobTimeout when another writer stored one Bellhop would refuse.</summary>
    private TimeSpan TimeoutOf(JobInfo job)
    {
        if (JobTimeout.FindProblem(job.Timeout) is null)
        {
            return job.Timeout;
        }

        var fallback = options.Value.DefaultJobTimeout;
        BellhopLog.StoredTimeoutInvalid(logger, job.Id, fallback);
        return fallback;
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
                lease.Lost();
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

    /// <summary>Marks the job succeeded, with the parameters the run set, and then raises OnSucceeded.</summary>
    private async Task SucceedAsync(
        IJobStore store, ClaimedJob claimed, IReadOnlyDictionary<string, string>? parameters, LeaseReckoning lease, CancellationToken stopping)
    {
        var job = claimed.Job;
        var recorded = await RecordAsync(
            store,
            claimed,
            "succeeded",
            JobTransitionReason.Succeeded,
            () => store.MarkJobSucceededAsync(job.Id, claimed.LeaseToken, node.Id, parameters, CancellationToken.None),
            lease,
            stopping).ConfigureAwait(false);
        if (recorded)
        {
            BellhopLog.JobSucceeded(logger, job.Id, job.Name, job.Attempt);
            await events.SucceededAsync(EventOf(job), stopping).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Marks the job failed, to be retried after its backoff, or dead-lettered, as <paramref name="verdict"/> says, with the
    /// exception and the parameters the run set, and then raises OnFailed or OnDeadLettered.
    /// </summary>
    private async Task FailAsync(
        IJobStore store,
        ClaimedJob claimed,
        Exception exception,
        RetryVerdict verdict,
        IReadOnlyDictionary<string, string>? parameters,
        LeaseReckoning lease,
        CancellationToken stopping)
    {
        var job = claimed.Job;
        var failure = JobFailure.From(exception);
        var recorded = await RecordAsync(
            store,
            claimed,
            verdict.Delay is null ? "dead-lettered" : "failed",
            verdict.Reason,
            () => store.MarkJobFailedAsync(job.Id, claimed.LeaseToken, node.Id, failure, verdict.Delay, verdict.Reason, parameters, CancellationToken.None),
            lease,
            stopping).ConfigureAwait(false);
        if (!recorded)
        {
            return;
        }

        var jobEvent = EventOf(job, exception);
        if (verdict.Delay is { } delay)
        {
            BellhopLog.JobRetryScheduled(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, delay);
            await events.FailedAsync(jobEvent, stopping).ConfigureAwait(false);
        }
        else
        {
            BellhopLog.JobDeadLettered(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, verdict.Reason);
            health.JobDeadLettered();
            await events.DeadLetteredAsync(jobEvent, stopping).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes the attempt's outcome. A write that fails is tried again every PollInterval, and once more when the lease
    /// ends by the node's reckoning, unless the worker is stopping; after that the job is left to its lease.
    /// </summary>
    /// <returns>Whether the store recorded the outcome; a refusal or a write given up is logged here.</returns>
    private async Task<bool> RecordAsync(
        IJobStore store,
        ClaimedJob claimed,
        string outcome,
        JobTransitionReason reason,
        Func<Task<bool>> write,
        LeaseReckoning lease,
        CancellationToken stopping)
    {
        var job = claimed.Job;
        var interval = options.Value.PollInterval;
        for (var attempts = 1; ; attempts++)
        {
            bool? marked = null;
            try
            {
                // Not cancelled by stopping: a stopping node still records how the attempts it ran ended.
                marked = await write().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // Giving up any earlier would give the slot back while the store still shows this node's lease.
                if (stopping.IsCancellationRequested || lease.Remaining <= TimeSpan.Zero)
                {
                    BellhopLog.JobCompletionAbandoned(logger, job.Id, job.Name, outcome, attempts, exception);
                    return false;
                }

                if (attempts == 1)
                {
                    BellhopLog.JobCompletionFailed(logger, job.Id, job.Name, outcome, interval, exception);
                }
                else
                {
                    BellhopLog.JobCompletionStillFailing(logger, job.Id, outcome, attempts, exception);
                }
            }

            if (marked is { } answered)
            {
                // Outside the try: a failed check is not a failed write, and is not tried again.
                if (answered || (attempts > 1 && await EarlierTryMarkedAsync(store, job, reason).ConfigureAwait(false)))
                {
                    return true;
                }

                BellhopLog.JobCompletionRefused(logger, job.Id, job.Name, outcome);
                return false;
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

    private JobEvent EventOf(JobInfo job, Exception? exception = null) =>
        new() { JobId = job.Id, JobName = job.Name, Queue = job.Queue, Attempt = job.Attempt, Node = node.Id, Exception = exception };

    /// <summary>
    /// Whether an earlier try whose answer was lost had written the outcome, since repeating that write is refused. Each
    /// claim counts one attempt, so this run's claim is the history's claim numbered by the run's attempt, whatever came
    /// after it: a failed job may already have been retried. The transition right after that claim must be this node's,
    /// with the outcome's reason.
    /// </summary>
    private async Task<bool> EarlierTryMarkedAsync(IJobStore store, JobInfo job, JobTransitionReason reason)
    {
        var history = await store.GetJobHistoryAsync(job.Id, CancellationToken.None).ConfigureAwait(false);
        if (history is null)
        {
            return false;
        }

        var claims = 0;
        for (var i = 0; i < history.Count - 1; i++)
        {
            if (history[i].Reason == JobTransitionReason.Claimed && ++claims == job.Attempt)
            {
                var ended = history[i + 1];
                return history[i].Node == node.Id && ended.From == JobState.Processing && ended.Reason == reason && ended.Node == node.Id;
            }
        }

        return false;
    }

    /// <summary>
    /// When a run's lease may end, by the node's clock, counted from the claim or the last renewal that answered or may
    /// have been applied; and whether the store refused a renewal, which makes the run stale.
    /// </summary>
    private sealed class LeaseReckoning(TimeProvider time, TimeSpan duration, JobId jobId, ILogger logger)
    {
        private long _since = time.GetTimestamp();
        private int _lost;
        private int _staleProgressLogged;

        public TimeSpan Duration => duration;

        public TimeSpan Remaining => duration - time.GetElapsedTime(Volatile.Read(ref _since));

        public void Renewed() => Volatile.Write(ref _since, time.GetTimestamp());

        public void Lost() => Volatile.Write(ref _lost, 1);

        /// <summary>
        /// Takes the handler's progress report. No progress is stored yet, so a report is dropped; one made after the run
        /// went stale is warned about, once per run, so a handler reporting in a loop does not flood the log.
        /// </summary>
        public Task ReportProgressAsync(double fraction, string? message)
        {
            if (Volatile.Read(ref _lost) == 1 && Interlocked.Exchange(ref _staleProgressLogged, 1) == 0)
            {
                BellhopLog.StaleProgressRefused(logger, jobId);
            }

            return Task.CompletedTask;
        }
    }
}
