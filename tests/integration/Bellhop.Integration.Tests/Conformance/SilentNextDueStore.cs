using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>A store whose promotion never reports the next due time, as one written before the look-ahead was.</summary>
internal sealed class SilentNextDueStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override async Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct) =>
        new((await base.PromoteDueJobsAsync(maxCount, lookAhead, node, ct)).Promoted, null);
}
