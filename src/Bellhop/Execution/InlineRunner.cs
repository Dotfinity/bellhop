using System.Diagnostics;
using System.Runtime.ExceptionServices;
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
/// Runs a claimed job to its end inside the caller's own call, rather than on a worker's claim loop: Inline execution's
/// creating calls, and the test harness's drain. Raises OnStarted, then OnSucceeded, OnFailed, OnDeadLettered or
/// OnCancelled after the write, as the claim loop does.
/// </summary>
/// <remarks>
/// <para>
/// Nothing runs in the background: the handler is awaited in the caller's flow, with no task of its own, so it starts on
/// the caller's thread, and it gets the caller's token. One gate guards every claim this runner makes, so a claim that
/// waits for another call's resumes on a pool thread, and its handler starts there. No lease is renewed and no timeout is enforced: the caller waits
/// for the handler however long it runs. A job's cancellation, requested while it ran, is read once the handler has
/// ended, and decides the outcome as on a worker: a handler that threw OperationCanceledException makes the job
/// cancelled, and so does a failure that would be retried, which only a run with retries has.
/// </para>
/// <para>
/// A creating call runs the jobs it stored enqueued, in its order, and after each job's outcome is written, first the
/// jobs deferred behind its concurrency key, one at a time, then the continuations its outcome released, all before the
/// call's next job. They run in the call's own loop, so a long chain does not deepen the stack; a handler's own creating
/// call nests, and one nested in <see cref="MaxInlineDepth"/> inline runs refuses to run what it stored.
/// </para>
/// <para>
/// A job whose concurrency key is held by as many processing jobs as its Max is deferred: it stays enqueued, the call goes
/// on without it, and the call of the next inline run with that key to end in this process runs it. A holder in another
/// process, or one the harness's drain runs, never runs it: it waits for a worker or the drain, and stays registered here
/// until an inline run with the key ends, which passes over it once it is no longer enqueued. A held key is judged
/// after the processing controls, so a job that its queue's concurrency limit also refuses is not deferred. A job whose rate limit is reached is not run and
/// stays enqueued for a worker or the drain, which judge the rate when they claim. The LongRunning limit is a worker's
/// option, so a run here is never judged by it.
/// </para>
/// <para>
/// The call runs all its work, then rethrows the first exception, in run order, that a job it ran threw, or the refusal of
/// a job it created that the store would not let it claim. A later one is not thrown: each is logged, and a job's is
/// stored with the job, dead-lettered as Inline execution never retries.
/// </para>
/// <para>
/// A failure of the store itself is thrown at once and ends the call's remaining work. A write of the outcome that fails
/// is not tried again: the caller gets the store's exception, and the job is left processing under its lease. The
/// caller's cancellation is checked before each job after the first; what has not run yet stays as the store has it, and
/// the caller gets OperationCanceledException even when a job it ran threw first.
/// </para>
/// <para>
/// A run is traced and measured as a worker's run is: a consumer span whose parent is the trace context stored on the job,
/// never the caller's activity, and the started, succeeded, failed, retried and dead-lettered counters, the scheduling
/// lag and the execution's duration. It holds no worker slot, so the active-workers gauge does not count it.
/// </para>
/// <para>
/// Every line of a run, from its claim to its outcome's events, is written in the job's own log scope, so a run nested in
/// another job's handler files none of them to that job's captured log. The execution attaches its capture to that
/// scope, rather than pushing a second one, so only its lines reach the job's own log, each carrying the job once.
/// </para>
/// </remarks>
internal sealed class InlineRunner(
    IOptions<BellhopOptions> options,
    JobExecutor executor,
    RetryDecider retries,
    JobEventDispatcher events,
    ContinuationReporter continuations,
    HealthSignals health,
    BellhopTracing tracing,
    BellhopMetrics metrics,
    NodeIdentity node,
    TimeProvider time,
    ILogger<InlineRunner> logger) : IDisposable
{
    /// <summary>
    /// The most inline runs one flow nests, each a handler's creating call inside another job's run, before a creating
    /// call refuses to run what it stored: each one deepens the stack.
    /// </summary>
    internal const int MaxInlineDepth = 32;

    // Every claim of a job by id, with the job's deferral when its key is held, and every look at the deferred jobs once a
    // holder has ended happen under it. So a job refused because of a holder is registered before that holder looks.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Per concurrency key, the jobs refused because it was held, in the order they were refused. Only under the gate.
    private readonly Dictionary<string, LinkedList<InlineWork>> _deferred = new(StringComparer.Ordinal);

    private readonly AsyncLocal<int> _depth = new();

    /// <summary>
    /// Runs the jobs a creating call stored enqueued, in order, under Inline execution's rules: each once, never retried,
    /// with the jobs its outcome releases and the jobs deferred behind its concurrency key; then rethrows the first
    /// exception a job it ran threw.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The call is nested in <see cref="MaxInlineDepth"/> inline runs, so nothing ran; or the store did not let this node
    /// claim one of <paramref name="created"/>, which did not run.
    /// </exception>
    public async Task RunCreatedAsync(IJobStore store, IReadOnlyList<InlineWork> created, CancellationToken ct)
    {
        if (created.Count == 0)
        {
            return;
        }

        if (_depth.Value >= MaxInlineDepth)
        {
            var job = created[0];
            var stored = created.Count == 1 ? "the job" : $"the {created.Count} jobs";
            BellhopLog.InlineRunsTooDeep(logger, created.Count, job.Id, job.Name, _depth.Value);
            throw new InvalidOperationException(
                $"Inline execution did not run {stored} this call stored, starting with job {job.Id} (\"{job.Name}\"): " +
                $"the call is nested in {_depth.Value} inline runs, each a handler's call inside another job's run, the most it " +
                "allows. The jobs stay enqueued. Work that enqueues itself recursively can schedule its next job instead, which " +
                "only stores it, and a test can run it with the test harness's RunPendingAsync.");
        }

        // The top is the next to run, so a job's follow-ups run before the work that was already waiting.
        var pending = new Stack<Step>(created.Reverse().Select(job => new Step(job, Created: true, TakesDeferred: false)));
        ExceptionDispatchInfo? first = null;
        for (var taken = 0; pending.TryPop(out var step); taken++)
        {
            // A key's turn checks once it knows a job waits, so a caller cancelled after its last job ends is not told so.
            if (taken > 0 && !step.TakesDeferred)
            {
                ct.ThrowIfCancellationRequested();
            }

            ClaimedJob? claimed;
            if (step.TakesDeferred)
            {
                claimed = await TakeDeferredAsync(store, step.Job.ConcurrencyKey!, ct).ConfigureAwait(false);
            }
            else
            {
                var claim = await ClaimAsync(store, step.Job, ct).ConfigureAwait(false);
                claimed = claim.Claimed;
                if (Refused(step, claim.Outcome) is { } refusal)
                {
                    first ??= ExceptionDispatchInfo.Capture(refusal);
                }
            }

            if (claimed is null)
            {
                continue;
            }

            var (failure, resolved) = await RunJobAsync(store, claimed, retry: false, ct).ConfigureAwait(false);
            if (failure is not null)
            {
                first ??= ExceptionDispatchInfo.Capture(failure);
            }

            var released = resolved?.Jobs ?? [];
            for (var i = released.Count - 1; i >= 0; i--)
            {
                if (released[i].State == JobState.Enqueued)
                {
                    pending.Push(new Step(InlineWork.Of(released[i]), Created: false, TakesDeferred: false));
                }
            }

            if (claimed.Job.ConcurrencyKey is not null)
            {
                pending.Push(new Step(InlineWork.Of(claimed.Job), Created: false, TakesDeferred: true));
            }
        }

        first?.Throw();
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>
    /// Runs a claimed job once and writes how its attempt ended. With <paramref name="retry"/> a failure is retried or
    /// dead-lettered as on a worker; without it, Inline execution's rule applies and it is dead-lettered.
    /// </summary>
    /// <returns>What the handler, its middleware or the execution threw, which is not thrown; null when it returned.</returns>
    public async Task<Exception?> RunAsync(IJobStore store, ClaimedJob claimed, bool retry, CancellationToken ct) =>
        (await RunJobAsync(store, claimed, retry, ct).ConfigureAwait(false)).Failure;

    /// <summary>Inline execution's verdict: no retry, with the reason the job was dead-lettered.</summary>
    internal static RetryVerdict NoRetry(JobInfo job, Exception exception) =>
        new(
            null,
            exception is PermanentJobFailureException ? JobTransitionReason.PermanentFailure
            : job.Attempt >= job.MaxAttempts ? JobTransitionReason.AttemptsExhausted
            : JobTransitionReason.InlineFailure);

    /// <summary>Logs a claim that claimed nothing, and returns the exception it costs the call, if any.</summary>
    private InvalidOperationException? Refused(Step step, JobClaimByIdOutcome outcome)
    {
        var job = step.Job;
        switch (outcome)
        {
            case JobClaimByIdOutcome.ConcurrencyKeyHeld:
                BellhopLog.InlineJobDeferred(logger, job.Id, job.Name, job.ConcurrencyKey!);
                return null;
            case JobClaimByIdOutcome.RateLimitReached:
                BellhopLog.InlineJobRateLimited(logger, job.Id, job.Name);
                return null;
            case JobClaimByIdOutcome.ProcessingControls or JobClaimByIdOutcome.NotEnqueued when step.Created:
                var reason = outcome == JobClaimByIdOutcome.ProcessingControls
                    ? "the maintenance pause is on, the queue is paused or at its concurrency limit, or the store pauses claims, as a Redis store does while it reconciles after a reset or until a worker node has initialised it"
                    : "it is no longer enqueued, as another node claimed it first or it was cancelled or deleted";
                BellhopLog.InlineJobNotClaimed(logger, job.Id, job.Name, job.Queue, reason);
                return new InvalidOperationException(
                    $"Job {job.Id} (\"{job.Name}\") in queue \"{job.Queue}\" was stored enqueued, but Inline execution could not " +
                    $"claim it to run it in this call, so it has not run: {reason}. It stays as the store has it.");
            case JobClaimByIdOutcome.ProcessingControls:
                BellhopLog.InlineReleasedJobNotClaimed(logger, job.Id, job.Name, job.Queue);
                return null;
            default:
                // Not enqueued any more: claimed, cancelled or deleted by another call since it was released.
                return null;
        }
    }

    /// <summary>Claims a job by id and, when its concurrency key is held, defers it behind the key's holders.</summary>
    private async Task<JobClaimById> ClaimAsync(IJobStore store, InlineWork job, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var claim = await ClaimByIdAsync(store, job, ct).ConfigureAwait(false);
            if (claim.Outcome == JobClaimByIdOutcome.ConcurrencyKeyHeld)
            {
                var key = job.ConcurrencyKey!;
                if (!_deferred.TryGetValue(key, out var waiting))
                {
                    _deferred[key] = waiting = new LinkedList<InlineWork>();
                }

                waiting.AddLast(job);
            }

            return claim;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Claims the first job deferred behind a concurrency key one of whose holders has just ended, passing over the jobs
    /// that cannot be claimed for another reason.
    /// </summary>
    /// <returns>The claimed job; null when none was deferred, or the key is held again.</returns>
    private async Task<ClaimedJob?> TakeDeferredAsync(IJobStore store, string key, CancellationToken ct)
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!_deferred.TryGetValue(key, out var waiting))
            {
                return null;
            }

            while (waiting.First is { } next)
            {
                ct.ThrowIfCancellationRequested();
                var job = next.Value;
                var claim = await ClaimByIdAsync(store, job, ct).ConfigureAwait(false);
                switch (claim.Outcome)
                {
                    case JobClaimByIdOutcome.Claimed:
                        waiting.RemoveFirst();
                        if (waiting.Count == 0)
                        {
                            _deferred.Remove(key);
                        }

                        return claim.Claimed;
                    case JobClaimByIdOutcome.ConcurrencyKeyHeld:
                        // Another holder took the key since: it takes this job when it ends.
                        return null;
                    case JobClaimByIdOutcome.ProcessingControls:
                        BellhopLog.InlineReleasedJobNotClaimed(logger, job.Id, job.Name, job.Queue);
                        break;
                    case JobClaimByIdOutcome.RateLimitReached:
                        BellhopLog.InlineJobRateLimited(logger, job.Id, job.Name);
                        break;
                }

                // Left enqueued for a worker or a drain, or not enqueued any more: claimed, cancelled or deleted since.
                waiting.RemoveFirst();
            }

            _deferred.Remove(key);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<JobClaimById> ClaimByIdAsync(IJobStore store, InlineWork job, CancellationToken ct)
    {
        var claim = await store.ClaimJobByIdAsync(job.Id, node.Id, options.Value.LeaseDuration, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned nothing from {nameof(IJobStore.ClaimJobByIdAsync)} for job {job.Id}; " +
                "it must return the claimed job, or why it claimed nothing.");
        if (claim.Outcome == JobClaimByIdOutcome.ConcurrencyKeyHeld && job.ConcurrencyKey is null)
        {
            throw new InvalidOperationException(
                $"The store {store.GetType().FullName} refused to claim job {job.Id} as its concurrency key is held, but the job " +
                "has no concurrency key.");
        }

        return claim;
    }

    private async Task<(Exception? Failure, ResolvedContinuations? Resolved)> RunJobAsync(
        IJobStore store, ClaimedJob claimed, bool retry, CancellationToken ct)
    {
        var job = claimed.Job;

        // The job's own scope, capturing nothing, from its claim to its outcome: run inside another job's handler, this
        // bookkeeping, whose failure line can quote the job's [Sensitive] values, would otherwise go to that job's log.
        var jobScope = new JobLogScope(job.Id, job.Name, job.Attempt, job.Queue, job.CorrelationId);
        using var jobScopeEntry = jobScope.Push(logger);
        BellhopLog.JobClaimed(logger, job.Id, job.Name, job.Attempt, job.LeaseExpiresAt);
        metrics.Started(job, claimed.Waited);

        // Not the caller's activity, such as the enqueue's: the execution belongs to the trace stored on the job, as on a
        // worker. Set in this call's flow only, so the caller's activity, and its depth, are current again once it returns.
        Activity.Current = null;
        _depth.Value++;
        var stored = executor.ReadTraceContext(job);
        var activity = tracing.StartProcess(job, stored);
        try
        {
            await events.StartedAsync(EventOf(job), ct).ConfigureAwait(false);
            var started = time.GetTimestamp();
            var outcome = await executor.ExecuteAsync(store, claimed, activity?.Context ?? stored, jobScope, ct).ConfigureAwait(false);
            var duration = time.GetElapsedTime(started);
            try
            {
                var resolved = await EndAsync(store, claimed, outcome, retry, activity, duration, ct).ConfigureAwait(false);
                return (outcome.Failure, resolved);
            }
            catch (Exception exception)
            {
                BellhopLog.InlineOutcomeNotWritten(logger, job.Id, job.Name, exception);
                throw;
            }
        }
        finally
        {
            tracing.End(activity);
        }
    }

    /// <returns>What the outcome's write resolved; null when the store refused it.</returns>
    private async Task<ResolvedContinuations?> EndAsync(
        IJobStore store, ClaimedJob claimed, ExecutionOutcome outcome, bool retry, Activity? activity, TimeSpan duration, CancellationToken ct)
    {
        var job = claimed.Job;
        if (outcome.Failure is not { } thrown)
        {
            metrics.ExecutionEnded(job, duration, failure: null);
            return await SucceedAsync(store, claimed, outcome.Parameters, outcome.Result, ct).ConfigureAwait(false);
        }

        // Not cancelled by the caller: the attempt has ended, and the store must hear how.
        var cancellationRequested = (await store.GetJobAsync(job.Id, CancellationToken.None).ConfigureAwait(false))?.CancellationRequested == true;
        if (thrown is OperationCanceledException && cancellationRequested)
        {
            metrics.ExecutionEnded(job, duration, failure: null);
            return await CancelAsync(store, claimed, null, outcome.Parameters, outcome.Masker, "threw OperationCanceledException", ct).ConfigureAwait(false);
        }

        BellhopLog.JobExecutionFailed(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, thrown);
        health.AttemptFailed();
        metrics.ExecutionEnded(job, duration, thrown);
        metrics.AttemptFailed(job, thrown);
        BellhopTracing.Failed(activity, thrown);
        var verdict = retry ? await retries.DecideAsync(job, thrown).ConfigureAwait(false) : NoRetry(job, thrown);
        if (verdict.Delay is not null && cancellationRequested)
        {
            return await CancelAsync(store, claimed, thrown, outcome.Parameters, outcome.Masker, "threw an exception that would have been retried", ct)
                .ConfigureAwait(false);
        }

        return await FailAsync(store, claimed, thrown, verdict, outcome.Parameters, outcome.Masker, ct).ConfigureAwait(false);
    }

    private async Task<ResolvedContinuations?> SucceedAsync(
        IJobStore store, ClaimedJob claimed, IReadOnlyDictionary<string, string>? parameters, StoredResult? result, CancellationToken ct)
    {
        var job = claimed.Job;
        var (resolved, written) = await ResultWrites.MarkSucceededAsync(store, job.Id, claimed.LeaseToken, node.Id, parameters, result)
            .ConfigureAwait(false);
        if (resolved is null)
        {
            BellhopLog.JobCompletionRefused(logger, job.Id, job.Name, "succeeded");
            return null;
        }

        ResultWrites.ReportDropped(logger, job, written, options.Value.ResultSizeLimit);

        BellhopLog.JobSucceeded(logger, job.Id, job.Name, job.Attempt);
        metrics.Succeeded(job);
        await events.SucceededAsync(EventOf(job), ct).ConfigureAwait(false);
        await continuations.ReportAsync(resolved, ct).ConfigureAwait(false);
        return resolved;
    }

    private async Task<ResolvedContinuations?> FailAsync(
        IJobStore store,
        ClaimedJob claimed,
        Exception exception,
        RetryVerdict verdict,
        IReadOnlyDictionary<string, string>? parameters,
        SensitiveValueMasker? masker,
        CancellationToken ct)
    {
        var job = claimed.Job;
        var failure = JobFailure.From(exception, masker);
        var jobEvent = EventOf(job, exception);
        if (await store.MarkJobFailedAsync(
            job.Id, claimed.LeaseToken, node.Id, failure, verdict.Delay, verdict.Reason, parameters, CancellationToken.None).ConfigureAwait(false)
            is { } marked)
        {
            if (verdict.Delay is { } delay)
            {
                BellhopLog.JobRetryScheduled(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, delay);
                metrics.Retried(job);
                await events.FailedAsync(jobEvent, ct).ConfigureAwait(false);
            }
            else
            {
                BellhopLog.JobDeadLettered(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, verdict.Reason);
                health.JobDeadLettered();
                metrics.DeadLettered(job);
                await events.DeadLetteredAsync(jobEvent, ct).ConfigureAwait(false);
            }

            await continuations.ReportAsync(marked, ct).ConfigureAwait(false);
            return marked;
        }

        // A retry is refused also when the job's cancellation was requested after it was read.
        if (verdict.Delay is not null && await store.MarkJobCancelledAsync(
            job.Id, claimed.LeaseToken, node.Id, failure, parameters, CancellationToken.None).ConfigureAwait(false) is { } cancelled)
        {
            BellhopLog.RequestedCancellationDone(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, "ended in a failure that would have been retried");
            await events.CancelledAsync(jobEvent, ct).ConfigureAwait(false);
            await continuations.ReportAsync(cancelled, ct).ConfigureAwait(false);
            return cancelled;
        }

        BellhopLog.JobCompletionRefused(logger, job.Id, job.Name, verdict.Delay is null ? "dead-lettered" : "failed");
        return null;
    }

    private async Task<ResolvedContinuations?> CancelAsync(
        IJobStore store,
        ClaimedJob claimed,
        Exception? exception,
        IReadOnlyDictionary<string, string>? parameters,
        SensitiveValueMasker? masker,
        string ending,
        CancellationToken ct)
    {
        var job = claimed.Job;
        var failure = exception is null ? null : JobFailure.From(exception, masker);
        if (await store.MarkJobCancelledAsync(job.Id, claimed.LeaseToken, node.Id, failure, parameters, CancellationToken.None).ConfigureAwait(false)
            is not { } resolved)
        {
            BellhopLog.JobCompletionRefused(logger, job.Id, job.Name, "cancelled");
            return null;
        }

        BellhopLog.RequestedCancellationDone(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, ending);
        await events.CancelledAsync(EventOf(job, exception), ct).ConfigureAwait(false);
        await continuations.ReportAsync(resolved, ct).ConfigureAwait(false);
        return resolved;
    }

    private JobEvent EventOf(JobInfo job, Exception? exception = null) =>
        new() { JobId = job.Id, JobName = job.Name, Queue = job.Queue, Attempt = job.Attempt, Node = node.Id, Exception = exception };

    /// <summary>
    /// A job to claim and run, which the call created or a run released, or, with <paramref name="TakesDeferred"/>, the
    /// turn of the jobs deferred behind the concurrency key of <paramref name="Job"/>, which has just ended.
    /// </summary>
    private readonly record struct Step(InlineWork Job, bool Created, bool TakesDeferred);
}
