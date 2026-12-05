using Bellhop.Jobs;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>Records when it started, by the job's id, and does no other work.</summary>
public sealed class CronTickHandler(CronTickRecorder recorder) : IJobHandler<CronTick>
{
    public Task HandleAsync(CronTick job, JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        recorder.RecordStart(ctx.JobId);
        return Task.CompletedTask;
    }
}
