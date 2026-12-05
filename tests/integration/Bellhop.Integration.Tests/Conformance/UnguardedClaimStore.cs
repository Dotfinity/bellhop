using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose claim has no atomic guard: it claims a job it read as enqueued without checking it still is, so a caller
/// that read before another claimed gets the job too. The race is made certain: when the queue reads empty, the job
/// claimed last is handed out again, once.
/// </summary>
internal sealed class UnguardedClaimStore(IJobStore inner) : ForwardingJobStore(inner)
{
    private readonly Lock _gate = new();
    private ClaimedJob? _last;

    public override async Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct)
    {
        var claimed = await base.ClaimJobAsync(claim, ct);
        lock (_gate)
        {
            if (claimed is not null)
            {
                _last = claimed;
                return claimed;
            }

            (claimed, _last) = (_last, null);
            return claimed;
        }
    }

    public override async Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct)
    {
        var answer = await base.ClaimJobByIdAsync(jobId, node, leaseDuration, ct);
        if (answer.Claimed is { } claimed)
        {
            lock (_gate)
            {
                _last = claimed;
            }
        }

        return answer;
    }
}
