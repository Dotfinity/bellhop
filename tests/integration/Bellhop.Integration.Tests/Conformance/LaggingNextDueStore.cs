using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose promotion measures the time until the next due job from a clock a fifth of a second behind the store's,
/// as one that reads its client's clock would.
/// </summary>
internal sealed class LaggingNextDueStore(IJobStore inner) : ForwardingJobStore(inner)
{
    private static readonly TimeSpan _lag = TimeSpan.FromMilliseconds(200);

    public override async Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct)
    {
        var promotion = await base.PromoteDueJobsAsync(maxCount, lookAhead, node, ct);
        return new(promotion.Promoted, promotion.NextDueIn + _lag);
    }
}
