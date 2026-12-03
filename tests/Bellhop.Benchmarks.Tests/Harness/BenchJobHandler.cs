using Bellhop.Jobs;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>Records its start and end, and does no other work, so a measure times Bellhop rather than a job.</summary>
public sealed class BenchJobHandler(ExecutionRecorder recorder) : IJobHandler<BenchJob>
{
    public Task HandleAsync(BenchJob job, JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        recorder.RecordStart(job.Sequence);
        recorder.RecordEnd(job.Sequence);
        return Task.CompletedTask;
    }
}
