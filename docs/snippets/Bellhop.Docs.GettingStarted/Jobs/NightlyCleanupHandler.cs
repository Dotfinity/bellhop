// Jobs/NightlyCleanupHandler.cs
using Bellhop.Jobs;

public sealed class NightlyCleanupHandler : IJobHandler<NightlyCleanup>
{
    public Task HandleAsync(NightlyCleanup job, JobContext ctx, CancellationToken ct)
        => Task.CompletedTask;              // your cleanup: expired sessions, old files
}
