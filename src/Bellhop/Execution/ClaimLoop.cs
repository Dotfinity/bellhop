using System.Diagnostics;
using Bellhop.Events;
using Bellhop.Health;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Telemetry;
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
/// <para>
/// While it runs jobs, the loop reads every PollInterval which of them have a cancellation request
/// (<see cref="CancellationWatch"/>) and signals their handlers' tokens. A run whose job's cancellation was requested
/// marks the job cancelled when its handler throws OperationCanceledException, and when it would otherwise be retried
/// or fail for its timeout; a normal return still succeeds, and a failure that dead-letters still does. A handler that
/// keeps running after its run gave it up, for its timeout, at shutdown or because the store refused its lease renewal,
/// is warned about and recorded in its attempt, and its slot comes back at once.
/// </para>
/// <para>
/// When the host stops, the loop stops claiming and gives the running jobs ShutdownTimeout to finish, renewing their
/// leases meanwhile. Once it has passed, it stops renewing, signals the tokens of the handlers still running, reads the
/// cancellation requests once more, and makes one check of each run: a job whose handler is still running, or threw
/// OperationCanceledException for the shutdown, is cancelled when its cancellation was requested, and otherwise handed
/// back with its attempt taken back, so another node can claim it at once. A job whose timeout signalled its token first
/// is left on its timeout path, unless its cancellation was requested. The loop then waits for those writes, and for the
/// outcomes of the runs whose handlers had ended by the check, until the host stops waiting, but not for the handlers
/// still running. A claim whose answer the host stopped waiting for, and which lands once the drain has begun, is handed
/// back without being run.
/// </para>
/// </remarks>
internal sealed class ClaimLoop(
    IOptions<BellhopOptions> options,
    JobRegistry jobs,
    JobExecutor executor,
    RetryDecider retries,
    JobEventDispatcher events,
    ContinuationReporter continuations,
    HealthSignals health,
    BellhopTracing tracing,
    BellhopMetrics metrics,
    SlotUsage usage,
    NodeIdentity node,
    TimeProvider time,
    ILogger<ClaimLoop> logger) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Task, JobRun> _executions = [];
    private IJobStore? _store;
    private StopSignal? _stopping;
    private StopSignal? _handingBack;
    private SemaphoreSlim? _slots;
    private CancellationWatch? _watch;
    private Task? _watching;
    private Task? _loop;
    private long? _stopRequestedAt;
    private bool _draining;

    // Only the claim loop reads and writes it: whether its last wait for work failed, so a streak is warned about once.
    private bool _workWaitFailing;

    /// <summary>
    /// Whether the loop is claiming, or was never needed: false once it has ended or faulted. A node with no job it could
    /// run starts no loop, and is not stalled for lacking one.
    /// </summary>
    public bool IsAlive => Volatile.Read(ref _loop) is not { IsCompleted: true };

    /// <summary>The runs under way and the slot time they have held, for the node's metrics samples.</summary>
    public SlotUsage Usage => usage;

    /// <summary>
    /// Starts claiming from <paramref name="queues"/>, at most <paramref name="limit"/> jobs at once and at most
    /// <paramref name="longRunningLimit"/> LongRunning ones, in strict order, or by weighted round-robin when
    /// <paramref name="queueWeights"/> has any. A node with no job it could run starts nothing.
    /// </summary>
    public void Start(
        IJobStore store, IReadOnlyList<string> queues, int limit, IReadOnlyDictionary<string, int> queueWeights, int? longRunningLimit)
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

        var claim = new JobClaim(node.Id, queues, names, options.Value.LeaseDuration, longRunningLimit);
        var order = queueWeights.Count == 0 ? null : new WeightedQueueOrder(queues, queueWeights);
        _store = store;
        _slots = new SemaphoreSlim(limit, limit);
        _stopping = new StopSignal();
        _handingBack = new StopSignal();
        var slots = _slots;
        var stopping = _stopping.Token;
        var handingBack = _handingBack.Token;
        var watch = _watch = new CancellationWatch(store, node, options.Value.PollInterval, time, logger);
        metrics.ObserveWorker(queues, RunningCount);

        // Until the jobs are handed back: a draining node still signals the handlers of the jobs it runs.
        _watching = Task.Run(() => watch.RunAsync(RunningJobs, handingBack), CancellationToken.None);
        _loop = Task.Run(() => RunAsync(store, claim, order, slots, stopping, handingBack), CancellationToken.None);
    }

    /// <summary>
    /// Stops claiming. A claim already sent is answered first, and a job it claimed runs like the others, so the loop
    /// makes no claim once this has returned, unless <paramref name="ct"/> ended the wait for that answer. ShutdownTimeout
    /// is counted from the first call.
    /// </summary>
    public async Task StopClaimingAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _loop) is not { } loop || Volatile.Read(ref _stopping) is not { } stopping)
        {
            return;
        }

        lock (_gate)
        {
            _stopRequestedAt ??= time.GetTimestamp();
        }

        await stopping.SignalAsync().ConfigureAwait(false);
        try
        {
            await loop.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The host gave up waiting; the drain that follows hands the running jobs back at once.
        }
    }

    /// <summary>
    /// Stops claiming and waits for the running jobs to end, until ShutdownTimeout has passed since claiming stopped or
    /// <paramref name="ct"/> is cancelled, whichever comes first. Then it stops renewing the leases of the jobs still
    /// running, signals their handlers' tokens and hands their jobs back, and returns without waiting for those handlers.
    /// </summary>
    /// <remarks>
    /// The store calls that hand jobs back are made once each, and one that fails leaves its job to lease expiry.
    /// <paramref name="ct"/> does not cancel them, but ends the wait for them, so a store that does not answer holds the
    /// stop up no longer than the host's own limit.
    /// </remarks>
    public async Task DrainAsync(CancellationToken ct)
    {
        await StopClaimingAsync(ct).ConfigureAwait(false);
        if (Volatile.Read(ref _loop) is not { } loop || _store is not { } store || Volatile.Read(ref _stopping) is not { } stopping)
        {
            return;
        }

        KeyValuePair<Task, JobRun>[] running;
        long stopRequestedAt;
        lock (_gate)
        {
            running = [.. _executions];
            stopRequestedAt = _stopRequestedAt ?? time.GetTimestamp();
            _draining = true;
        }

        var shutdownTimeout = options.Value.ShutdownTimeout;
        var left = shutdownTimeout - time.GetElapsedTime(stopRequestedAt);
        try
        {
            await Task.WhenAll(running.Select(r => r.Key))
                .WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, time, ct)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            var remaining = StillRunning(running);
            BellhopLog.ShutdownTimeoutPassed(logger, remaining.Count, shutdownTimeout);
            await HandBackAsync(store, remaining, stopping.Token, ct).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var remaining = StillRunning(running);
            BellhopLog.WorkerStoppedWithRunningJobs(logger, remaining.Count, shutdownTimeout);
            await HandBackAsync(store, remaining, stopping.Token, ct).ConfigureAwait(false);
            return;
        }

        // Disposed only when nothing is left that could still use them: no run, and no claim still waiting for its answer.
        if (!loop.IsCompleted)
        {
            return;
        }

        if (_handingBack is { } watchStop)
        {
            // No job is left to signal.
            await watchStop.SignalAsync().ConfigureAwait(false);
        }

        try
        {
            await (_watching ?? Task.CompletedTask).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The host stopped waiting before the watch had ended; it may still use the resources, so they are kept.
            return;
        }

        // Only the first drain to get here disposes them, so another that ends at the same time never uses them disposed.
        if (Interlocked.CompareExchange(ref _loop, null, loop) != loop)
        {
            return;
        }

        stopping.Dispose();
        _handingBack?.Dispose();
        _slots?.Dispose();
        _watching = null;
        _watch = null;
        _stopping = null;
        _handingBack = null;
        _slots = null;
        _store = null;
        _stopRequestedAt = null;
        _draining = false;
    }

    /// <summary>Ends a loop the host disposes without stopping it first, or while a stop is still running.</summary>
    public void Dispose()
    {
        Volatile.Read(ref _stopping)?.Dispose();
        Volatile.Read(ref _handingBack)?.Dispose();
    }

    private static List<KeyValuePair<Task, JobRun>> StillRunning(KeyValuePair<Task, JobRun>[] running) =>
        [.. running.Where(r => !r.Key.IsCompleted)];

    private int RunningCount()
    {
        lock (_gate)
        {
            return _executions.Count;
        }
    }

    private JobRun[] RunningJobs()
    {
        lock (_gate)
        {
            return [.. _executions.Values];
        }
    }

    /// <summary>
    /// Hands back the jobs still running once ShutdownTimeout has passed: their leases are no longer renewed, their
    /// handlers' tokens are signalled, their cancellation requests are read, and each run is checked once. A job whose
    /// handler is still running, or ended cancelled for the shutdown, is cancelled when its cancellation was requested,
    /// and otherwise released with its attempt taken back; one whose handler ended otherwise writes its own outcome; one
    /// whose timeout signalled its token first is left on its timeout path unless its cancellation was requested. It
    /// returns once those writes and the outcomes being written have answered, so the host does not end the process under
    /// them, or once <paramref name="ct"/> is cancelled.
    /// </summary>
    private async Task HandBackAsync(IJobStore store, List<KeyValuePair<Task, JobRun>> runs, CancellationToken stopping, CancellationToken ct)
    {
        if (_handingBack is { } handingBack)
        {
            await handingBack.SignalAsync().ConfigureAwait(false);
        }

        var signalled = runs.Select(r => r.Value.Timeout.SignalShutdownAsync()).ToArray();
        try
        {
            // A handler that reacts to its token at once has ended by the check; the host's limit bounds a callback that blocks.
            await Task.WhenAll(signalled).WaitAsync(ct).ConfigureAwait(false);
        }
#pragma warning disable RCS1075 // The comment below says why the failure is dropped.
        catch (Exception)
#pragma warning restore RCS1075
        {
            // The host stopped waiting, which only ends this wait, or a callback of the handler's threw, which is the
            // handler's own failure; either way every run is still checked.
        }

        await ReadRequestsForCheckAsync(runs.Select(r => r.Value).ToArray(), ct).ConfigureAwait(false);

        // A write is made once, and a run of a stopping node gives up its outcome after one failed write.
        var writes = new List<Task>(runs.Count);
        foreach (var (execution, run) in runs)
        {
            if (run.Timeout.TimedOut && !run.CancellationRequested)
            {
                if (run.HandlerHasEnded)
                {
                    // Ended, or abandoned: the run is writing its timeout.
                    writes.Add(execution);
                }
                else
                {
                    BellhopLog.TimedOutJobLeftAtShutdown(logger, run.Job.Id, run.Job.Name, run.Job.Attempt, run.Job.MaxAttempts);
                }
            }
            else if (run.TryTakeForShutdown())
            {
                writes.Add(SettleAtShutdownAsync(store, run, stopping));
            }
            else
            {
                // The handler ended first, and the run is writing its own outcome.
                writes.Add(execution);
            }
        }

        try
        {
            await Task.WhenAll(writes).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The host stopped waiting: the writes go on for as long as the process does, and log how they ended.
        }
    }

    /// <summary>
    /// Hands one job back to the store, once, or cancels it when the store refuses the release because its cancellation
    /// was requested since the node last read the requests. Never throws: the outcome is logged.
    /// </summary>
    private async Task ReleaseAsync(IJobStore store, JobRun run, bool stillRunning, CancellationToken stopping)
    {
        var job = run.Job;
        try
        {
            // Not cancelled by the host's stop: the release is what lets another node take the job without waiting for its lease.
            if (await store.ReleaseJobAsync(job.Id, run.Claimed.LeaseToken, node.Id, CancellationToken.None).ConfigureAwait(false))
            {
                BellhopLog.JobReleasedAtShutdown(logger, job.Id, job.Name, job.Attempt, node.Id);
                metrics.Interrupted(job);
                return;
            }
        }
        catch (Exception exception)
        {
            BellhopLog.JobReleaseFailed(logger, job.Id, job.Name, options.Value.LeaseDuration, exception);
            return;
        }

        // Left to its lease instead, the job would be dead-lettered at its last attempt although its cancellation was requested.
        if (!await CancelAtShutdownAsync(store, run, stillRunning, stopping).ConfigureAwait(false))
        {
            BellhopLog.JobReleaseRefused(logger, job.Id, job.Name);
        }
    }

    /// <summary>
    /// Reads the node's cancellation requests for the shutdown check, which decides on them as they are now. A read that
    /// fails leaves the check with the requests the node already knew of; a job whose request it misses is refused its
    /// release, and is cancelled then.
    /// </summary>
    private async Task ReadRequestsForCheckAsync(JobRun[] runs, CancellationToken ct)
    {
        if (_watch is not { } watch || runs.All(run => run.CancellationRequested))
        {
            return;
        }

        try
        {
            watch.Mark(runs, await watch.ReadAsync(ct).ConfigureAwait(false), signal: false);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            BellhopLog.CancellationCheckFailedAtShutdown(logger, exception);
        }
#pragma warning disable RCS1075 // The comment below says why the failure is dropped.
        catch (Exception)
#pragma warning restore RCS1075
        {
            // The host stopped waiting: the check goes on with the requests already known.
        }
    }

    /// <summary>
    /// The shutdown check's write for a run it took: the job is cancelled when its cancellation was requested, and handed
    /// back otherwise. A handler still running is abandoned, which is warned about and recorded in its attempt. Never
    /// throws: the outcome is logged.
    /// </summary>
    private async Task SettleAtShutdownAsync(IJobStore store, JobRun run, CancellationToken stopping)
    {
        var job = run.Job;
        var detached = run.TryDetach();
        if (detached)
        {
            BellhopLog.HandlerAbandonedAtShutdown(
                logger, job.Id, job.Name, job.Attempt, node.Id, run.CancellationRequested ? "cancelled" : "handed back");
        }

        if (!run.CancellationRequested)
        {
            await ReleaseAsync(store, run, detached, stopping).ConfigureAwait(false);
        }
        else if (!await CancelAtShutdownAsync(store, run, detached, stopping).ConfigureAwait(false))
        {
            BellhopLog.JobCompletionRefused(logger, job.Id, job.Name, "cancelled");
        }

        if (detached)
        {
            await RecordDetachmentAsync(store, run, AttemptDetachment.Abandoned).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Marks a job the node gives up at shutdown cancelled, as its cancellation was requested, and raises OnCancelled.
    /// Never throws: a failed write is logged here.
    /// </summary>
    /// <returns>False when the store refused the write, which the caller logs; true otherwise.</returns>
    private async Task<bool> CancelAtShutdownAsync(IJobStore store, JobRun run, bool stillRunning, CancellationToken stopping)
    {
        var job = run.Job;
        ResolvedContinuations? resolved;
        try
        {
            // Not cancelled by the host's stop, as a release is not.
            resolved = await store.MarkJobCancelledAsync(job.Id, run.Claimed.LeaseToken, node.Id, null, null, CancellationToken.None).ConfigureAwait(false);
            if (resolved is null)
            {
                return false;
            }
        }
        catch (Exception exception)
        {
            BellhopLog.JobCompletionAbandoned(logger, job.Id, job.Name, "cancelled", 1, _stoppingReason, exception);
            return true;
        }

        var ending = stillRunning ? "was still running at shutdown"
            : run.HandlerWasCalled ? "threw OperationCanceledException at shutdown"
            : "was stopped by the shutdown before its handler was called";
        BellhopLog.RequestedCancellationDone(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, ending);
        await events.CancelledAsync(EventOf(job), stopping).ConfigureAwait(false);
        await continuations.ReportAsync(resolved, stopping).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Records in the run's attempt that its handler runs on without its claim. Never throws: a record that fails, or
    /// finds no attempt because the job is gone, leaves only the warning already logged.
    /// </summary>
    private async Task RecordDetachmentAsync(IJobStore store, JobRun run, AttemptDetachment detachment)
    {
        try
        {
            await store.RecordDetachmentAsync(run.Job.Id, run.Claimed.LeaseToken, detachment, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            BellhopLog.DetachmentNotRecorded(logger, run.Job.Id, run.Job.Attempt, detachment, exception);
        }
    }

    private async Task RunAsync(
        IJobStore store, JobClaim claim, WeightedQueueOrder? order, SemaphoreSlim slots, CancellationToken stopping, CancellationToken handingBack)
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
                claimed = await store.ClaimJobAsync(order is null ? claim : claim.InQueueOrder(order.Next()), stopping).ConfigureAwait(false);
                if (claimed is not null)
                {
                    order?.Claimed(claimed.Job.Queue);
                }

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
                    await WaitForWorkOrPollAsync(store, interval, stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            var job = claimed.Job;
            BellhopLog.JobClaimed(logger, job.Id, job.Name, job.Attempt, job.LeaseExpiresAt);
            metrics.Started(job, claimed.Waited);
            var lease = new LeaseReckoning(time, claim.LeaseDuration);

            // Counted from the claim, so the attempt's time includes its OnStarted observers. Made before the run starts, so
            // a shutdown that finds the run can always signal its token.
            var run = new JobRun(claimed, new RunTimeout(TimeoutOf(job), options.Value.TimeoutGracePeriod, time));
            if (!TryTrack(run, () => RunJobAsync(store, run, lease, slots, stopping, handingBack)))
            {
                // The host stopped waiting for this claim's answer and the drain began without it: the job is handed back
                // unrun, and the loop ends without giving the slot back, as the drain may already have disposed of them.
                run.Timeout.Dispose();
                await ReleaseAsync(store, run, stillRunning: false, stopping).ConfigureAwait(false);
                return;
            }
        }
    }

    /// <summary>
    /// Waits PollInterval, or less when the store says work may have arrived. A wait for work that fails, or ends
    /// cancelled though the loop did not cancel it, is logged and the poll is waited for, so a store that keeps failing
    /// it never makes the loop claim without pause.
    /// </summary>
    private async Task WaitForWorkOrPollAsync(IJobStore store, TimeSpan interval, CancellationToken stopping)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var poll = Task.Delay(interval, time, waiting.Token);
        Task work;
        try
        {
            work = store.WaitForWorkAsync(waiting.Token);
        }
        catch (Exception exception)
        {
            work = Task.FromException(exception);
        }

        if (await Task.WhenAny(poll, work).ConfigureAwait(false) == work && !stopping.IsCancellationRequested)
        {
            if (work.IsCompletedSuccessfully)
            {
                _workWaitFailing = false;
            }
            else
            {
                var failure = work.Exception?.GetBaseException()
                    ?? new OperationCanceledException("The store ended its wait for work as cancelled, though Bellhop did not cancel it.");
                if (_workWaitFailing)
                {
                    BellhopLog.WorkWaitStillFailing(logger, interval, failure);
                }
                else
                {
                    _workWaitFailing = true;
                    BellhopLog.WorkWaitFailed(logger, interval, failure);
                }

                await poll.ConfigureAwait(false);
            }
        }

        await waiting.CancelAsync().ConfigureAwait(false);

        // The wait that lost ends cancelled; a failure it ends with instead is no news.
        _ = work.ContinueWith(
            static ended => _ = ended.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        stopping.ThrowIfCancellationRequested();
    }

    /// <summary>Starts the run and tracks it for the drain, unless the drain has begun.</summary>
    private bool TryTrack(JobRun run, Func<Task> execute)
    {
        Task execution;
        lock (_gate)
        {
            if (_draining)
            {
                return false;
            }

            usage.Started();
            execution = Task.Run(execute, CancellationToken.None);
            _executions.Add(execution, run);
        }

        // Runs at once when the execution has already ended.
        _ = execution.ContinueWith(
            ended =>
            {
                lock (_gate)
                {
                    _executions.Remove(ended);
                }

                usage.Ended();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return true;
    }

    /// <summary>
    /// Runs one claimed job to its end. Never throws: every failure is logged with the job's id. A run that the node's
    /// shutdown cancelled, or took to hand its job back or cancel it, writes nothing: the shutdown check does.
    /// </summary>
    private async Task RunJobAsync(
        IJobStore store, JobRun run, LeaseReckoning lease, SemaphoreSlim slots, CancellationToken stopping, CancellationToken handingBack)
    {
        var claimed = run.Claimed;
        var job = claimed.Job;
        Activity? activity = null;
        try
        {
            using var timeout = run.Timeout;

            // Never the activity of whatever started the worker, which the run's flow inherited: a job that stored no
            // trace context runs in a trace of its own, and so do the jobs its handler creates.
            Activity.Current = null;
            var stored = executor.ReadTraceContext(job);

            // Current for the run's flow, so the handler's own spans and the jobs it creates belong to the execution.
            activity = tracing.StartProcess(job, stored);
            ExecutionOutcome outcome;
            RunEnd end;

            // Linked to the hand-back, so a node that hands its jobs back renews none of their leases from then on.
            using (var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(handingBack))
            {
                var heartbeat = HeartbeatAsync(store, run, lease, slots, heartbeatStop.Token);
                try
                {
                    // After the heartbeat started, so a slow observer cannot let the lease run out.
                    await events.StartedAsync(EventOf(job), stopping).ConfigureAwait(false);
                    if (timeout.ShutdownSignalled)
                    {
                        // The shutdown came before the handler started, so it never runs here: the check settles the job.
                        run.EndCancelledForShutdown();
                        return;
                    }

                    // The timeout signals the handler's token, and so do a cancellation request and the shutdown.
                    (outcome, var abandoned, var duration) = await ExecuteAsync(store, run, lease, activity?.Context ?? stored).ConfigureAwait(false);
                    if (!abandoned && !run.CancellationRequested && !timeout.TimedOut && timeout.ShutdownSignalled &&
                        outcome.Failure is OperationCanceledException)
                    {
                        // The handler honoured the shutdown: not a failure, and the check settles the job as if still running.
                        metrics.ExecutionEnded(job, duration, failure: null);
                        run.EndCancelledForShutdown();
                        return;
                    }

                    if (!run.TryEnd())
                    {
                        // The shutdown check found the handler still running and settled the job first.
                        metrics.ExecutionEnded(job, duration, failure: null);
                        return;
                    }

                    // Still under the heartbeat, so a slow retry policy cannot let the lease run out.
                    end = await DecideAsync(store, run, outcome, abandoned).ConfigureAwait(false);

                    // An attempt whose handler threw or timed out carries its exception, whatever came of it.
                    metrics.ExecutionEnded(job, duration, end.Exception);
                    if (end.Exception is { } failed)
                    {
                        metrics.AttemptFailed(job, failed);
                        BellhopTracing.Failed(activity, failed);
                    }
                }
                finally
                {
                    await heartbeatStop.CancelAsync().ConfigureAwait(false);
                    await heartbeat.ConfigureAwait(false);
                }
            }

            if (end.Cancel)
            {
                await CancelAsync(store, claimed, end.Exception, outcome.Parameters, outcome.Masker, end.Ending, lease, stopping).ConfigureAwait(false);
            }
            else if (end.Verdict is { } verdict)
            {
                await FailAsync(store, claimed, end.Exception!, verdict, outcome.Parameters, outcome.Masker, lease, stopping).ConfigureAwait(false);
            }
            else
            {
                await SucceedAsync(store, claimed, outcome.Parameters, outcome.Result, lease, stopping).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            BellhopLog.JobRunFailed(logger, job.Id, job.Name, exception);
        }
        finally
        {
            if (run.TryGiveSlotBack())
            {
                slots.Release();
            }

            tracing.End(activity);
        }
    }

    /// <summary>
    /// Runs the job's middleware and handler with the run's token. A run still going when the timeout signals it gets the
    /// grace period to end, and one still going after that is abandoned to run on in the process.
    /// </summary>
    /// <returns>
    /// How the handler ended, whether it was abandoned instead, still running, and how long it ran until it ended or was
    /// abandoned.
    /// </returns>
    private async Task<(ExecutionOutcome Outcome, bool Abandoned, TimeSpan Duration)> ExecuteAsync(
        IJobStore store, JobRun run, LeaseReckoning lease, ActivityContext traceContext)
    {
        var job = run.Job;
        var timeout = run.Timeout;
        var started = time.GetTimestamp();

        // On a thread of its own, so a handler that blocks without awaiting can still be abandoned.
        var execution = Task.Run(
            () => executor.ExecuteAsync(store, run.Claimed, traceContext, runScope: null, timeout.Token), CancellationToken.None);
        run.Started(execution);
        var ended = await timeout.WaitAsync(
            execution,
            () => BellhopLog.JobTimeoutSignalled(logger, job.Id, job.Name, job.Attempt, timeout.Timeout, timeout.GracePeriod)).ConfigureAwait(false);
        var outcome = ended ? await execution.ConfigureAwait(false) : new ExecutionOutcome(null, null);
        return (outcome, !ended, time.GetElapsedTime(started));
    }

    /// <summary>
    /// Decides how a run whose handler ended, or was abandoned after its timeout, ends: exactly one rule applies. A
    /// cancellation request makes it cancelled when the handler threw OperationCanceledException, was abandoned, or threw
    /// a failure the retry policy would retry. Otherwise an abandoned handler, or one that threw OperationCanceledException
    /// after its timeout, timed out; any other exception is an ordinary failure; and a return is a success.
    /// </summary>
    private async Task<RunEnd> DecideAsync(IJobStore store, JobRun run, ExecutionOutcome outcome, bool abandoned)
    {
        var job = run.Job;
        var timeout = run.Timeout;
        if (abandoned)
        {
            // Not when the node already gave the handler up, because its renewal was refused or at shutdown.
            if (run.TryDetach())
            {
                BellhopLog.HandlerAbandoned(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, timeout.GracePeriod, node.Id);
                await RecordDetachmentAsync(store, run, AttemptDetachment.Abandoned).ConfigureAwait(false);
            }

            // A timed-out attempt is an ordinary failed attempt, so it counts toward the failure rate too.
            health.AttemptFailed();
            var timedOut = new TimeoutException(
                $"Job {job.Id} ran longer than its timeout of {JobTimeout.Format(timeout.Timeout)}, and its handler was still " +
                $"running {JobTimeout.Format(timeout.GracePeriod)} after its cancellation token was signalled, so it was abandoned.");
            return run.CancellationRequested
                ? RunEnd.Cancelled(timedOut, "was still running TimeoutGracePeriod after its timeout")
                : await TimedOutAsync(job, timedOut).ConfigureAwait(false);
        }

        switch (outcome.Failure)
        {
            case OperationCanceledException when run.CancellationRequested:
                return RunEnd.Cancelled(null, "threw OperationCanceledException");
            case OperationCanceledException canceled when timeout.TimedOut:
                BellhopLog.JobTimedOut(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, canceled);
                health.AttemptFailed();
                return await TimedOutAsync(
                    job,
                    new TimeoutException(
                        $"Job {job.Id} ran longer than its timeout of {JobTimeout.Format(timeout.Timeout)}, and its handler threw " +
                        "OperationCanceledException after its cancellation token was signalled.",
                        canceled)).ConfigureAwait(false);
            case { } thrown:
                BellhopLog.JobExecutionFailed(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, thrown);
                health.AttemptFailed();
                var verdict = await retries.DecideAsync(job, thrown).ConfigureAwait(false);
                return verdict.Delay is not null && run.CancellationRequested
                    ? RunEnd.Cancelled(thrown, "threw an exception that would have been retried")
                    : RunEnd.Failed(thrown, verdict);
            default:
                return default;
        }
    }

    private async Task<RunEnd> TimedOutAsync(JobInfo job, TimeoutException timedOut)
    {
        var verdict = await retries.DecideAsync(job, timedOut).ConfigureAwait(false);
        return RunEnd.Failed(timedOut, verdict with { Reason = JobTransitionReason.Timeout });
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

    /// <summary>
    /// Renews the run's lease every LeaseDuration / 3 until <paramref name="stop"/>. A renewal the store refuses makes the
    /// run stale and ends the renewals; a handler still running then is warned about and recorded in its attempt, and its
    /// slot comes back, since the node no longer holds its claim.
    /// </summary>
    private async Task HeartbeatAsync(IJobStore store, JobRun run, LeaseReckoning lease, SemaphoreSlim slots, CancellationToken stop)
    {
        var claimed = run.Claimed;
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
                await LostLeaseAsync(store, run, slots).ConfigureAwait(false);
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
    /// Lets go of a run whose renewal the store refused while its handler still runs: the store no longer shows this
    /// node's lease, so the slot comes back and the node may claim again, while the handler runs on outside the limit.
    /// </summary>
    private async Task LostLeaseAsync(IJobStore store, JobRun run, SemaphoreSlim slots)
    {
        if (!run.TryDetach())
        {
            return;
        }

        var job = run.Job;
        BellhopLog.HandlerLostLease(logger, job.Id, job.Name, job.Attempt, node.Id);
        if (run.TryGiveSlotBack())
        {
            slots.Release();
        }

        await RecordDetachmentAsync(store, run, AttemptDetachment.LeaseLost).ConfigureAwait(false);
    }

    /// <summary>Marks the job succeeded, with the parameters the run set, and then raises OnSucceeded.</summary>
    private async Task SucceedAsync(
        IJobStore store,
        ClaimedJob claimed,
        IReadOnlyDictionary<string, string>? parameters,
        StoredResult? result,
        LeaseReckoning lease,
        CancellationToken stopping)
    {
        var job = claimed.Job;
        StoredResult? written = null;
        var recorded = await RecordAsync(
            store,
            claimed,
            "succeeded",
            [JobTransitionReason.Succeeded],
            async () =>
            {
                var (resolved, stored) = await ResultWrites.MarkSucceededAsync(store, job.Id, claimed.LeaseToken, node.Id, parameters, result)
                    .ConfigureAwait(false);
                written = stored;
                return resolved is null ? null : new Recorded(JobState.Succeeded, resolved);
            },
            lease,
            stopping).ConfigureAwait(false);
        if (recorded is { } succeeded)
        {
            ResultWrites.ReportDropped(logger, job, written, options.Value.ResultSizeLimit);
            BellhopLog.JobSucceeded(logger, job.Id, job.Name, job.Attempt);
            metrics.Succeeded(job);
            await events.SucceededAsync(EventOf(job), stopping).ConfigureAwait(false);
            await continuations.ReportAsync(succeeded.Continuations, stopping).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Marks the job failed, to be retried after its backoff, or dead-lettered, as <paramref name="verdict"/> says, with the
    /// exception, its texts masked by <paramref name="masker"/>, and the parameters the run set, and then raises OnFailed or
    /// OnDeadLettered. A retry or a timeout that the store refuses because the job's cancellation was requested meanwhile
    /// marks the job cancelled instead, and raises OnCancelled.
    /// </summary>
    private async Task FailAsync(
        IJobStore store,
        ClaimedJob claimed,
        Exception exception,
        RetryVerdict verdict,
        IReadOnlyDictionary<string, string>? parameters,
        SensitiveValueMasker? masker,
        LeaseReckoning lease,
        CancellationToken stopping)
    {
        var job = claimed.Job;

        // Bellhop's timeout exception is masked too, as its text holds the handler's exception, which it wraps.
        var failure = JobFailure.From(exception, masker);
        var cancellable = verdict.Delay is not null || verdict.Reason == JobTransitionReason.Timeout;
        var recorded = await RecordAsync(
            store,
            claimed,
            verdict.Delay is null ? "dead-lettered" : "failed",
            cancellable ? [verdict.Reason, JobTransitionReason.Cancelled] : [verdict.Reason],
            async () =>
            {
                var state = verdict.Delay is null ? JobState.DeadLettered : JobState.Failed;
                if (await store.MarkJobFailedAsync(
                    job.Id, claimed.LeaseToken, node.Id, failure, verdict.Delay, verdict.Reason, parameters, CancellationToken.None).ConfigureAwait(false)
                    is { } marked)
                {
                    return new Recorded(state, marked);
                }

                // Refused also when the job's cancellation was requested since this node last read the requests.
                return cancellable && await store.MarkJobCancelledAsync(
                    job.Id, claimed.LeaseToken, node.Id, failure, parameters, CancellationToken.None).ConfigureAwait(false)
                    is { } cancelled
                    ? new Recorded(JobState.Cancelled, cancelled)
                    : null;
            },
            lease,
            stopping).ConfigureAwait(false);

        var jobEvent = EventOf(job, exception);
        switch (recorded?.State)
        {
            case JobState.Failed:
                BellhopLog.JobRetryScheduled(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, verdict.Delay!.Value);
                metrics.Retried(job);
                await events.FailedAsync(jobEvent, stopping).ConfigureAwait(false);
                break;
            case JobState.DeadLettered:
                BellhopLog.JobDeadLettered(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, verdict.Reason);
                health.JobDeadLettered();
                metrics.DeadLettered(job);
                await events.DeadLetteredAsync(jobEvent, stopping).ConfigureAwait(false);
                break;
            case JobState.Cancelled:
                BellhopLog.RequestedCancellationDone(
                    logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, "ended in a failure that would have been retried, or a timeout");
                await events.CancelledAsync(jobEvent, stopping).ConfigureAwait(false);
                break;
        }

        if (recorded is { } ended)
        {
            await continuations.ReportAsync(ended.Continuations, stopping).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Marks the job cancelled, as its cancellation was requested, with the exception, if any, its texts masked by
    /// <paramref name="masker"/>, and the parameters the run set, and then raises OnCancelled.
    /// </summary>
    private async Task CancelAsync(
        IJobStore store,
        ClaimedJob claimed,
        Exception? exception,
        IReadOnlyDictionary<string, string>? parameters,
        SensitiveValueMasker? masker,
        string ending,
        LeaseReckoning lease,
        CancellationToken stopping)
    {
        var job = claimed.Job;
        var failure = exception is null ? null : JobFailure.From(exception, masker);
        var recorded = await RecordAsync(
            store,
            claimed,
            "cancelled",
            [JobTransitionReason.Cancelled],
            async () => await store.MarkJobCancelledAsync(job.Id, claimed.LeaseToken, node.Id, failure, parameters, CancellationToken.None).ConfigureAwait(false)
                is { } resolved ? new Recorded(JobState.Cancelled, resolved) : null,
            lease,
            stopping).ConfigureAwait(false);
        if (recorded is { } cancelled)
        {
            BellhopLog.RequestedCancellationDone(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, ending);
            await events.CancelledAsync(EventOf(job, exception), stopping).ConfigureAwait(false);
            await continuations.ReportAsync(cancelled.Continuations, stopping).ConfigureAwait(false);
        }
    }

    // Why an outcome write that failed is given up, as the log tells it.
    private const string _stoppingReason = "the worker is stopping, so it tries no more";

    /// <summary>
    /// Writes the attempt's outcome. A write that fails is tried again every PollInterval, and once more when the lease
    /// ends by the node's reckoning, unless the worker is stopping. A write still failing then has its lease renewed
    /// once, while the store still holds the job under this run's claim, and is tried on until that lease ends: a
    /// store's own retries, such as SQL Server's after deadlocks, can use up a lease within a single try, and the run
    /// is still live. After that the job is left to its lease. The write answers the state it left the job in with the
    /// continuations it resolved, or null when the store refused it, and <paramref name="reasons"/> are the reasons it
    /// records, by which a try whose answer was lost is recognised.
    /// </summary>
    /// <returns>
    /// The state the store left the job in and the continuations the write resolved, none known for a try whose answer was
    /// lost; null when it recorded nothing, a refusal or a write given up, which is logged here.
    /// </returns>
    private async Task<Recorded?> RecordAsync(
        IJobStore store,
        ClaimedJob claimed,
        string outcome,
        IReadOnlyList<JobTransitionReason> reasons,
        Func<Task<Recorded?>> write,
        LeaseReckoning lease,
        CancellationToken stopping)
    {
        var job = claimed.Job;
        var interval = options.Value.PollInterval;
        WriteRenewal? renewal = null;
        for (var attempts = 1; ; attempts++)
        {
            var answered = false;
            Recorded? marked = null;
            try
            {
                // Not cancelled by stopping: a stopping node still records how the attempts it ran ended.
                marked = await write().ConfigureAwait(false);
                answered = true;
            }
            catch (Exception exception)
            {
                if (stopping.IsCancellationRequested)
                {
                    BellhopLog.JobCompletionAbandoned(logger, job.Id, job.Name, outcome, attempts, _stoppingReason, exception);
                    return null;
                }

                // Giving up any earlier would give the slot back while the store still shows this node's lease.
                if (lease.Remaining <= TimeSpan.Zero)
                {
                    var renewing = renewal is null;
                    renewal ??= await RenewForWriteAsync(store, claimed, outcome, attempts, lease).ConfigureAwait(false);
                    if (!renewing || renewal == WriteRenewal.Refused)
                    {
                        // A try that threw may have been applied, and that refuses the renewal too: no other node has the job.
                        if (renewal == WriteRenewal.Refused && await EarlierTryMarkedAsync(store, job, reasons).ConfigureAwait(false) is { } earlier)
                        {
                            return new Recorded(earlier, ResolvedContinuations.None);
                        }

                        BellhopLog.JobCompletionAbandoned(logger, job.Id, job.Name, outcome, attempts, GiveUpReason(renewal.Value), exception);
                        return null;
                    }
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

            if (answered)
            {
                if (marked is not null)
                {
                    return marked;
                }

                // Outside the try: a failed check is not a failed write, and is not tried again.
                // The continuations that try resolved are not known here, so they are not reported.
                if (attempts > 1 && await EarlierTryMarkedAsync(store, job, reasons).ConfigureAwait(false) is { } earlier)
                {
                    return new Recorded(earlier, ResolvedContinuations.None);
                }

                BellhopLog.JobCompletionRefused(logger, job.Id, job.Name, outcome);
                return null;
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

    /// <summary>
    /// Renews the lease of a run whose outcome write was still failing when the lease ran out by the node's reckoning, so
    /// the write can go on while the store still holds the job under this run's claim.
    /// </summary>
    private async Task<WriteRenewal> RenewForWriteAsync(IJobStore store, ClaimedJob claimed, string outcome, int attempts, LeaseReckoning lease)
    {
        var job = claimed.Job;
        DateTimeOffset? expiresAt;
        // A renewal that does not answer within a lease is taken as lost, so the write is not held up for good.
        using var unanswered = new CancellationTokenSource(lease.Duration, time);
        try
        {
            expiresAt = await store.RenewLeaseAsync(job.Id, claimed.LeaseToken, lease.Duration, unanswered.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // A renewal whose answer was lost may have been applied, so the slot is held for the lease it may have given.
            lease.Renewed();
            BellhopLog.JobCompletionLeaseRenewalFailed(logger, job.Id, job.Name, outcome, attempts, exception);
            return WriteRenewal.Unknown;
        }

        if (expiresAt is not { } renewedTo)
        {
            return WriteRenewal.Refused;
        }

        lease.Renewed();
        BellhopLog.JobCompletionLeaseRenewed(logger, job.Id, job.Name, outcome, attempts, renewedTo);
        return WriteRenewal.Renewed;
    }

    private static string GiveUpReason(WriteRenewal renewal) => renewal switch
    {
        WriteRenewal.Refused =>
            "the lease ran out while the write kept failing, and the store no longer holds the job under this run's claim",
        WriteRenewal.Renewed => "the write still failed when the lease, renewed once for it, ran out again",
        _ => "the write still failed when the lease ran out again, after a renewal for it that failed too",
    };

    private JobEvent EventOf(JobInfo job, Exception? exception = null) =>
        new() { JobId = job.Id, JobName = job.Name, Queue = job.Queue, Attempt = job.Attempt, Node = node.Id, Exception = exception };

    /// <summary>
    /// Whether an earlier try whose answer was lost had written the outcome, since repeating that write is refused. Each
    /// claim counts one attempt, each shutdown release takes one back and a requeue starts the count again from zero, as
    /// it resets the job's attempt number, so this run's claim is the last claim in the history that brought the count
    /// to the run's attempt, whatever came after it: a failed job may already have been retried. No later claim can
    /// bring it there again, since only this node's shutdown could release this run's claim, and it does not once the
    /// run writes its outcome. The transition right after that claim must be this node's, with one of the outcome's
    /// reasons.
    /// </summary>
    /// <returns>The state the earlier try left the job in; null when no earlier try wrote the outcome.</returns>
    private async Task<JobState?> EarlierTryMarkedAsync(IJobStore store, JobInfo job, IReadOnlyList<JobTransitionReason> reasons)
    {
        var history = await store.GetJobHistoryAsync(job.Id, CancellationToken.None).ConfigureAwait(false);
        if (history is null)
        {
            return null;
        }

        var attempt = 0;
        var claimAt = -1;
        for (var i = 0; i < history.Count - 1; i++)
        {
            if (history[i].Reason == JobTransitionReason.Claimed && ++attempt == job.Attempt)
            {
                claimAt = i;
            }
            else if (history[i].Reason == JobTransitionReason.Shutdown)
            {
                attempt--;
            }
            else if (history[i].Reason == JobTransitionReason.Requeued)
            {
                attempt = 0;
            }
        }

        if (claimAt < 0)
        {
            return null;
        }

        var ended = history[claimAt + 1];
        return history[claimAt].Node == node.Id && ended.From == JobState.Processing && reasons.Contains(ended.Reason) && ended.Node == node.Id
            ? ended.To
            : null;
    }

    /// <summary>An outcome the store wrote: the state it left the job in, and the continuations that write resolved.</summary>
    private readonly record struct Recorded(JobState State, ResolvedContinuations Continuations);

    /// <summary>
    /// How a run whose handler ended is written: cancelled, failed with a verdict, or, when neither, succeeded.
    /// </summary>
    private readonly record struct RunEnd(bool Cancel, Exception? Exception, RetryVerdict? Verdict, string Ending)
    {
        public static RunEnd Cancelled(Exception? exception, string ending) => new(true, exception, null, ending);

        public static RunEnd Failed(Exception exception, RetryVerdict verdict) => new(false, exception, verdict, string.Empty);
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
    }
}
