using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.ScanFixtures.Alpha;

public sealed record AlphaJob(string Text) : IJob;

public sealed class AlphaJobHandler : IJobHandler<AlphaJob>
{
    public Task HandleAsync(AlphaJob job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}

[JobName("alpha-report")]
public sealed record AlphaReportJob(int Rows) : IJob<int>;

public sealed class AlphaReportHandler : IJobHandler<AlphaReportJob, int>
{
    public Task<int> HandleAsync(AlphaReportJob job, JobContext ctx, CancellationToken ct) => Task.FromResult(job.Rows);
}

[Queue("attribute-queue")]
[Priority(1)]
[Recurring("alpha-nightly", "0 3 * * *")]
public sealed record AttributedAlphaJob : IJob;

public sealed class AttributedAlphaJobHandler : IJobHandler<AttributedAlphaJob>
{
    public Task HandleAsync(AttributedAlphaJob job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Declared here and handled in the Beta assembly.</summary>
public sealed record CrossAssemblyJob : IJob;

/// <summary>No assembly has a handler for it.</summary>
public sealed record UnhandledJob : IJob;

public abstract class AbstractAlphaHandler : IJobHandler<UnhandledJob>
{
    public abstract Task HandleAsync(UnhandledJob job, JobContext ctx, CancellationToken ct);
}

public sealed class GenericAlphaHandler<TJob> : IJobHandler<TJob>
    where TJob : IJob
{
    public Task HandleAsync(TJob job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
