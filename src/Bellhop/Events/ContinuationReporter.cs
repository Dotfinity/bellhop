using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Events;

/// <summary>
/// Reports the continuations a store write of this node resolved, and the batches it moved: logs each one, and raises
/// OnCancelled for each continuation cancelled, after the write committed. A continuation enqueued raises no event:
/// OnEnqueued is raised once per job, when it is created, and a release is no creation, as a promotion is none. Never
/// throws.
/// </summary>
internal sealed class ContinuationReporter(JobEventDispatcher events, NodeIdentity node, ILogger<ContinuationReporter> logger)
{
    /// <summary>Reports every batch and continuation the write moved, the batches first, then the jobs in the order the store listed them.</summary>
    public async Task ReportAsync(ResolvedContinuations continuations, CancellationToken ct)
    {
        foreach (var batch in continuations.Batches)
        {
            BellhopLog.BatchStateChanged(logger, batch.Id, batch.Name, batch.State);
        }

        foreach (var job in continuations.Jobs)
        {
            var batchId = job is { BatchId: { } id, ContinuationCondition: { } condition } && ContinuationRules.IsBatchCondition(condition)
                ? id
                : null;
            switch (job.State)
            {
                case JobState.Enqueued when batchId is not null:
                    BellhopLog.BatchContinuationEnqueued(logger, job.Id, job.Name, batchId);
                    break;
                case JobState.Enqueued:
                    BellhopLog.ContinuationEnqueued(logger, job.Id, job.Name, job.ParentId);
                    break;
                case JobState.Cancelled when batchId is not null:
                    BellhopLog.BatchContinuationCancelled(logger, job.Id, job.Name, batchId);
                    await RaiseCancelledAsync(job.Id, job.Name, job.Queue, job.Attempt, ct).ConfigureAwait(false);
                    break;
                case JobState.Cancelled:
                    await CancelledAsync(job.Id, job.Name, job.Queue, job.Attempt, job.ParentId, ct).ConfigureAwait(false);
                    break;
            }
        }
    }

    /// <summary>
    /// Reports a continuation cancelled because of its parent's outcome or removal: by a write that resolved it, or by its
    /// creation behind a parent whose outcome already decided it.
    /// </summary>
    public Task CancelledAsync(JobId jobId, string jobName, string queue, int attempt, JobId? parentId, CancellationToken ct)
    {
        BellhopLog.ContinuationCancelled(logger, jobId, jobName, parentId);
        return RaiseCancelledAsync(jobId, jobName, queue, attempt, ct);
    }

    private Task RaiseCancelledAsync(JobId jobId, string jobName, string queue, int attempt, CancellationToken ct) =>
        events.CancelledAsync(new JobEvent { JobId = jobId, JobName = jobName, Queue = queue, Attempt = attempt, Node = node.Id }, ct);
}
