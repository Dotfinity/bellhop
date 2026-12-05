using System.Collections.Concurrent;
using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.PostgreSql.Tests.Hosting;

[JobName("instance-a-job")]
public sealed record InstanceAJob(int Number) : IJob;

[JobName("instance-b-job")]
public sealed record InstanceBJob(int Number) : IJob;

/// <summary>The jobs one Bellhop instance ran, registered in that instance's container only.</summary>
public sealed class InstanceRecorder
{
    public ConcurrentQueue<(string Job, JobId Id)> Ran { get; } = new();
}

public sealed class InstanceJobHandler<TJob>(InstanceRecorder recorder) : IJobHandler<TJob>
    where TJob : IJob
{
    public Task HandleAsync(TJob job, JobContext ctx, CancellationToken ct)
    {
        recorder.Ran.Enqueue((typeof(TJob).Name, ctx.JobId));
        return Task.CompletedTask;
    }
}
