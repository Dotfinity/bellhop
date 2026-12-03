using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose sample removal ignores the time it is given, as a delete bounded only by its count does: it removes the
/// samples it is asked to however young they are.
/// </summary>
internal sealed class AgelessSampleRemovalStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct) =>
        base.RemoveNodeSamplesAsync(DateTimeOffset.MaxValue, maxCount, ct);
}
