using Bellhop.Jobs;

/// <summary>The recurring job's handler, which the page leaves to the application.</summary>
public sealed class NightlyCleanupHandler : IJobHandler<NightlyCleanup>
{
    public Task HandleAsync(NightlyCleanup job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
