using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A store whose GetUtcNowAsync answers <paramref name="behind"/> earlier than the clock its other calls judge by, as a
/// store whose clock went back between a node's read of the due jobs and its read of the time.
/// </summary>
internal sealed class ClockBehindStore(IJobStore inner, TimeSpan behind) : ForwardingJobStore(inner)
{
    public override async Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct) => await base.GetUtcNowAsync(ct) - behind;
}
