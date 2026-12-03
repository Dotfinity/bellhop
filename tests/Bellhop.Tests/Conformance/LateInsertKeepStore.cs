using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose record removes the launches past the newest it keeps before it inserts the new one, as a removal that
/// cannot see the insert of its own step does: one launch more than the record keeps stays.
/// </summary>
internal sealed class LateInsertKeepStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct) =>
        base.RecordLaunchAsync(launch, keep is >= 1 and < NewLaunch.MaxKeep ? keep + 1 : keep, ct);
}
