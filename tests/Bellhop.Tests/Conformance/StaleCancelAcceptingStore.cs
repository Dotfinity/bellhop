using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store that answers a cancellation it refused as if it were written: a cancel sent under a token that no longer
/// holds the job, after another node re-claimed it, looks accepted, though nothing changes. The claim suite's other
/// checks send no cancel, so only its stale-write check can catch this.
/// </summary>
internal sealed class StaleCancelAcceptingStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override async Task<ResolvedContinuations?> MarkJobCancelledAsync(
        JobId jobId,
        string leaseToken,
        string node,
        JobFailure? failure,
        IReadOnlyDictionary<string, string>? parameters,
        CancellationToken ct) =>
        await base.MarkJobCancelledAsync(jobId, leaseToken, node, failure, parameters, ct) ?? ResolvedContinuations.None;
}
