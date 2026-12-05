using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>The no-op job every measure enqueues; its sequence number identifies it in the <see cref="ExecutionRecorder"/>.</summary>
[JobName("bellhop-benchmark.no-op")]
public sealed record BenchJob(long Sequence) : IJob
{
    /// <summary>The probe that proves a node runs before a measure starts; never a sample.</summary>
    public const long ProbeSequence = -1;
}
