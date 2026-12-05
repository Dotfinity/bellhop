using System.Collections.Concurrent;
using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.PostgreSql.Tests.Namespaces;

/// <summary>
/// The job every application of the namespace tests registers, under one name on the default queue; <see cref="App"/>
/// says which application enqueued it, so a node that ran another application's job shows it.
/// </summary>
[JobName("namespaced-job")]
public sealed record NamespacedJob(string App, int Number) : IJob;

/// <summary>The jobs one application's nodes ran, registered in that application's containers only.</summary>
public sealed class NamespaceRecorder
{
    public ConcurrentQueue<(string App, int Number, JobId Id)> Ran { get; } = new();
}

public sealed class NamespacedJobHandler(NamespaceRecorder recorder) : IJobHandler<NamespacedJob>
{
    public Task HandleAsync(NamespacedJob job, JobContext ctx, CancellationToken ct)
    {
        recorder.Ran.Enqueue((job.App, job.Number, ctx.JobId));
        return Task.CompletedTask;
    }
}
