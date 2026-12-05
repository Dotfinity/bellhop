using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose promotion reports the next due time however far ahead it is, as an unbounded seek does: it ignores the
/// look-ahead it is given, though it still refuses one of zero or less.
/// </summary>
internal sealed class UnboundedLookAheadStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct) =>
        base.PromoteDueJobsAsync(maxCount, lookAhead > TimeSpan.Zero ? TimeSpan.MaxValue : lookAhead, node, ct);
}
