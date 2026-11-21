using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Bellhop.Events;
using Bellhop.Health;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Storage;
using Bellhop.Telemetry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Execution;

/// <summary>
/// Runs a claimed job to its end inside the caller's own call, rather than on a worker's claim loop: Inline execution's
/// enqueue, and the test harness's drain. Raises OnStarted, then OnSucceeded, OnFailed, OnDeadLettered or OnCancelled
/// after the write, as the claim loop does.
/// </summary>
/// <remarks>
/// <para>
/// Nothing runs in the background: the handler is awaited in the caller's flow, with no task of its own, so it starts on
/// the caller's thread, and it gets the caller's token. No lease is renewed and no timeout is enforced: the caller waits
/// for the handler however long it runs. A job's cancellation, requested while it ran, is read once the handler has
/// ended, and decides the outcome as on a worker: a handler that threw OperationCanceledException makes the job
/// cancelled, and so does a failure that would be retried, which only a run with retries has.
/// </para>
/// <para>
/// A write of the outcome that fails is not tried again: the caller gets the store's exception, and the job is left
/// processing under its lease.
/// </para>
/// <para>
/// A run is traced and measured as a worker's run is: a consumer span whose parent is the trace context stored on the job,
/// never the caller's activity, and the started, succeeded, failed, retried and dead-lettered counters, the scheduling
/// lag and the execution's duration. It holds no worker slot, so the active-workers gauge does not count it.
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
    ILogger<InlineRunner> logger)
{
    private static readonly Func<double, string?, Task> NoProgress = static (_, _) => Task.CompletedTask;

    /// <summary>
    /// Runs a job just created enqueued in the caller's call, under Inline execution's rules: once, never retried, and
    /// its handler's exception rethrown to the caller once the outcome is written.
    /// </summary>
    /// <exception cref="InvalidOperationException">The store did not let this node claim the job, so it did not run.</exception>
    public async Task RunEnqueuedAsync(IJobStore store, JobId jobId, string jobName, string queue, CancellationToken ct)
    {
        var claim = await store.ClaimJobByIdAsync(jobId, node.Id, options.Value.LeaseDuration, ct).ConfigureAwait(false);
        if (claim.Claimed is not { } claimed)
        {
            BellhopLog.InlineJobNotClaimed(logger, jobId, jobName, queue);
            throw new InvalidOperationException(
                $"Job {jobId} (\"{jobName}\") was stored enqueued, but Inline execution could not claim it to run it in this " +
                $"call, so it has not run: the maintenance pause is on, the queue \"{queue}\" is paused or at its concurrency " +
                "limit, or another node claimed it first. It stays as the store has it.");
        }

        if (await RunAsync(store, claimed, retry: false, ct).ConfigureAwait(false) is { } failure)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    /// <summary>
    /// Runs a claimed job once and writes how its attempt ended. With <paramref name="retry"/> a failure is retried or
    /// dead-lettered as on a worker; without it, Inline execution's rule applies and it is dead-lettered.
    /// </summary>
    /// <returns>What the handler, its middleware or the execution threw, which is not thrown; null when it returned.</returns>
    public async Task<Exception?> RunAsync(IJobStore store, ClaimedJob claimed, bool retry, CancellationToken ct)
    {
        var job = claimed.Job;
        BellhopLog.JobClaimed(logger, job.Id, job.Name, job.Attempt, job.LeaseExpiresAt);
        metrics.Started(job, claimed.Waited);

        // Not the caller's activity, such as the enqueue's: the execution belongs to the trace stored on the job, as on a
        // worker. Set in this call's flow only, so the caller's activity is current again once it returns.
        Activity.Current = null;
        var stored = executor.ReadTraceContext(job);
        var activity = tracing.StartProcess(job, stored);
        try
        {
            await events.StartedAsync(EventOf(job), ct).ConfigureAwait(false);
            var started = time.GetTimestamp();
            var outcome = await executor.ExecuteAsync(job, activity?.Context ?? stored, NoProgress, ct).ConfigureAwait(false);
            var duration = time.GetElapsedTime(started);
            try
            {
                await EndAsync(store, claimed, outcome, retry, activity, duration, ct).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                BellhopLog.InlineOutcomeNotWritten(logger, job.Id, job.Name, exception);
                throw;
            }

            return outcome.Failure;
        }
        finally
        {
            tracing.End(activity);
        }
    }

    /// <summary>Inline execution's verdict: no retry, with the reason the job was dead-lettered.</summary>
    internal static RetryVerdict NoRetry(JobInfo job, Exception exception) =>
        new(
            null,
            exception is PermanentJobFailureException ? JobTransitionReason.PermanentFailure
            : job.Attempt >= job.MaxAttempts ? JobTransitionReason.AttemptsExhausted
            : JobTransitionReason.InlineFailure);

    private async Task EndAsync(
        IJobStore store, ClaimedJob claimed, ExecutionOutcome outcome, bool retry, Activity? activity, TimeSpan duration, CancellationToken ct)
    {
        var job = claimed.Job;
        if (outcome.Failure is not { } thrown)
        {
            metrics.ExecutionEnded(job, duration, failure: null);
            await SucceedAsync(store, claimed, outcome.Parameters, outcome.Result, ct).ConfigureAwait(false);
            return;
        }

        // Not cancelled by the caller: the attempt has ended, and the store must hear how.
        var cancellationRequested = (await store.GetJobAsync(job.Id, CancellationToken.None).ConfigureAwait(false))?.CancellationRequested == true;
        if (thrown is OperationCanceledException && cancellationRequested)
        {
            metrics.ExecutionEnded(job, duration, failure: null);
            await CancelAsync(store, claimed, null, outcome.Parameters, "threw OperationCanceledException", ct).ConfigureAwait(false);
            return;
        }

        BellhopLog.JobExecutionFailed(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, thrown);
        health.AttemptFailed();
        metrics.ExecutionEnded(job, duration, thrown);
        metrics.AttemptFailed(job, thrown);
        BellhopTracing.Failed(activity, thrown);
        var verdict = retry ? await retries.DecideAsync(job, thrown).ConfigureAwait(false) : NoRetry(job, thrown);
        if (verdict.Delay is not null && cancellationRequested)
        {
            await CancelAsync(store, claimed, thrown, outcome.Parameters, "threw an exception that would have been retried", ct).ConfigureAwait(false);
            return;
        }

        await FailAsync(store, claimed, thrown, verdict, outcome.Parameters, ct).ConfigureAwait(false);
    }

    private async Task SucceedAsync(
        IJobStore store, ClaimedJob claimed, IReadOnlyDictionary<string, string>? parameters, StoredResult? result, CancellationToken ct)
    {
        var job = claimed.Job;
        var (resolved, written) = await ResultWrites.MarkSucceededAsync(store, job.Id, claimed.LeaseToken, node.Id, parameters, result)
            .ConfigureAwait(false);
        if (resolved is null)
        {
            BellhopLog.JobCompletionRefused(logger, job.Id, job.Name, "succeeded");
            return;
        }

        ResultWrites.ReportDropped(logger, job, written, options.Value.ResultSizeLimit);

        BellhopLog.JobSucceeded(logger, job.Id, job.Name, job.Attempt);
        metrics.Succeeded(job);
        await events.SucceededAsync(EventOf(job), ct).ConfigureAwait(false);
        await continuations.ReportAsync(resolved, ct).ConfigureAwait(false);
    }

    private async Task FailAsync(
        IJobStore store,
        ClaimedJob claimed,
        Exception exception,
        RetryVerdict verdict,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct)
    {
        var job = claimed.Job;
        var failure = JobFailure.From(exception);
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
            return;
        }

        // A retry is refused also when the job's cancellation was requested after it was read.
        if (verdict.Delay is not null && await store.MarkJobCancelledAsync(
            job.Id, claimed.LeaseToken, node.Id, failure, parameters, CancellationToken.None).ConfigureAwait(false) is { } cancelled)
        {
            BellhopLog.RequestedCancellationDone(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, "ended in a failure that would have been retried");
            await events.CancelledAsync(jobEvent, ct).ConfigureAwait(false);
            await continuations.ReportAsync(cancelled, ct).ConfigureAwait(false);
            return;
        }

        BellhopLog.JobCompletionRefused(logger, job.Id, job.Name, verdict.Delay is null ? "dead-lettered" : "failed");
    }

    private async Task CancelAsync(
        IJobStore store,
        ClaimedJob claimed,
        Exception? exception,
        IReadOnlyDictionary<string, string>? parameters,
        string ending,
        CancellationToken ct)
    {
        var job = claimed.Job;
        var failure = exception is null ? null : JobFailure.From(exception);
        if (await store.MarkJobCancelledAsync(job.Id, claimed.LeaseToken, node.Id, failure, parameters, CancellationToken.None).ConfigureAwait(false)
            is not { } resolved)
        {
            BellhopLog.JobCompletionRefused(logger, job.Id, job.Name, "cancelled");
            return;
        }

        BellhopLog.RequestedCancellationDone(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, ending);
        await events.CancelledAsync(EventOf(job, exception), ct).ConfigureAwait(false);
        await continuations.ReportAsync(resolved, ct).ConfigureAwait(false);
    }

    private JobEvent EventOf(JobInfo job, Exception? exception = null) =>
        new() { JobId = job.Id, JobName = job.Name, Queue = job.Queue, Attempt = job.Attempt, Node = node.Id, Exception = exception };
}
