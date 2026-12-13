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
/// What follows the store's write of how an attempt ended, on a worker and in Inline execution alike: the log line, the
/// metrics, the health signal, the job's event and then the continuations the write released, in that order.
/// </summary>
/// <remarks>
/// Each method logs through the caller's logger, so the lines keep the claim loop's or the inline runner's category.
/// </remarks>
internal sealed class OutcomeReporter(
    IOptions<BellhopOptions> options,
    JobEventDispatcher events,
    ContinuationReporter continuations,
    HealthSignals health,
    BellhopMetrics metrics,
    NodeIdentity node)
{
    /// <summary>
    /// Reports a job the store marked succeeded, warning when <paramref name="written"/>, the result it stored, marks one
    /// larger than the limit, and raises OnSucceeded.
    /// </summary>
    public async Task ReportSucceededAsync(
        ILogger logger, JobInfo job, StoredResult? written, ResolvedContinuations resolved, CancellationToken ct)
    {
        ResultWrites.ReportDropped(logger, job, written, options.Value.ResultSizeLimit);
        BellhopLog.JobSucceeded(logger, job.Id, job.Name, job.Attempt);
        metrics.Succeeded(job);
        await events.SucceededAsync(JobEvent.Of(job, node.Id), ct).ConfigureAwait(false);
        await continuations.ReportAsync(resolved, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reports a job the store marked failed, to be retried after the verdict's delay, or dead-lettered when it has none,
    /// and raises OnFailed or OnDeadLettered.
    /// </summary>
    public async Task ReportFailedAsync(
        ILogger logger, JobInfo job, Exception exception, RetryVerdict verdict, ResolvedContinuations resolved, CancellationToken ct)
    {
        var jobEvent = JobEvent.Of(job, node.Id, exception);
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

        await continuations.ReportAsync(resolved, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reports a job the store marked cancelled, as its cancellation was requested, with <paramref name="ending"/> telling
    /// how its attempt ended, and raises OnCancelled.
    /// </summary>
    public async Task ReportCancelledAsync(
        ILogger logger, JobInfo job, Exception? exception, string ending, ResolvedContinuations resolved, CancellationToken ct)
    {
        BellhopLog.RequestedCancellationDone(logger, job.Id, job.Name, job.Attempt, job.MaxAttempts, ending);
        await events.CancelledAsync(JobEvent.Of(job, node.Id, exception), ct).ConfigureAwait(false);
        await continuations.ReportAsync(resolved, ct).ConfigureAwait(false);
    }
}
