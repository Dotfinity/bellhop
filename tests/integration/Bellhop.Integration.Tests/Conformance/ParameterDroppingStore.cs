using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>A store that persists no parameters: creates drop the job's, and a run's outcome drops the ones it gives.</summary>
internal sealed class ParameterDroppingStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct) =>
        base.CreateJobAsync(Dropped(job), node, ct);

    public override Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct) =>
        base.CreateJobsAsync([.. jobs.Select(Dropped)], node, ct);

    public override Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct) =>
        base.CreateContinuationAsync(Dropped(job), condition, node, ct);

    public override Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct) =>
        base.CreateChainAsync([.. steps.Select(Dropped)], node, ct);

    public override Task<ResolvedContinuations?> MarkJobSucceededAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        base.MarkJobSucceededAsync(jobId, leaseToken, node, null, ct);

    public override Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(
        JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, StoredResult result, CancellationToken ct) =>
        base.MarkJobSucceededWithResultAsync(jobId, leaseToken, node, null, result, ct);

    public override Task<ResolvedContinuations?> MarkJobFailedAsync(
        JobId jobId,
        string leaseToken,
        string node,
        JobFailure failure,
        TimeSpan? retryDelay,
        JobTransitionReason reason,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct) =>
        base.MarkJobFailedAsync(jobId, leaseToken, node, failure, retryDelay, reason, null, ct);

    public override Task<ResolvedContinuations?> MarkJobCancelledAsync(
        JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
        base.MarkJobCancelledAsync(jobId, leaseToken, node, failure, null, ct);

    private static NewJob Dropped(NewJob job) => NewJobCopy.With(job, job.UniqueKey, parameters: null);
}
