using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose job counts take in a transition exactly at the window's start, as a query that compares with "at or
/// after" instead of "after" does.
/// </summary>
internal sealed class InclusiveWindowCountsStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override async Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct)
    {
        var tick = window > TimeSpan.Zero && window < TimeSpan.MaxValue ? TimeSpan.FromTicks(1) : TimeSpan.Zero;
        var read = await base.GetJobCountsAsync(window + tick, ct);
        return new JobCounts(read.At, window, read.ByState, read.Succeeded, read.FailedAttempts);
    }
}
