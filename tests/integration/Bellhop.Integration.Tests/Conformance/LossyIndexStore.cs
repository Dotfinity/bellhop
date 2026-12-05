using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>An index that loses entries: every other add answers that it added the entry but stores nothing.</summary>
internal sealed class LossyIndexStore(IJobStore inner) : ForwardingJobStore(inner)
{
    private int _adds;

    public override Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) =>
        Interlocked.Increment(ref _adds) % 2 == 0 ? Task.FromResult(true) : base.AddAsync(jobId, index, value, ct);
}
