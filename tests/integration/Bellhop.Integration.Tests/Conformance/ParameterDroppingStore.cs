using System.Data.Common;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>A store that persists no parameters: creates drop the job's, and a run's outcome drops the ones it gives.</summary>
internal sealed class ParameterDroppingStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override Task<JobCreation> CreateJobAsync(NewJob job, DbTransaction? transaction, string node, CancellationToken ct) =>
        base.CreateJobAsync(Dropped(job), transaction, node, ct);

    public override Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct) =>
        base.CreateJobsAsync([.. jobs.Select(Dropped)], node, ct);

    public override Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct) =>
        base.CreateContinuationAsync(Dropped(job), condition, node, ct);

    public override Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct) =>
        base.CreateChainAsync([.. steps.Select(Dropped)], node, ct);

    public override Task<RunEnded?> EndRunAsync(JobId jobId, string leaseToken, string node, RunOutcome outcome, CancellationToken ct) =>
        base.EndRunAsync(jobId, leaseToken, node, Dropped(outcome), ct);

    private static RunOutcome Dropped(RunOutcome outcome) => outcome.State switch
    {
        JobState.Succeeded => RunOutcome.Succeeded(result: outcome.Result),
        JobState.Cancelled => RunOutcome.Cancelled(outcome.Failure),
        JobState.Enqueued => outcome,
        _ => RunOutcome.Failed(outcome.Failure!, outcome.RetryDelay, outcome.Reason),
    };

    private static NewJob Dropped(NewJob job) => NewJobCopy.With(job, job.UniqueKey, parameters: null);
}
