using Bellhop.Jobs;
using Bellhop.ScanFixtures.Alpha;

namespace Bellhop.ScanFixtures.Beta;

public sealed record BetaJob(int Number) : IJob;

public sealed class BetaJobHandler : IJobHandler<BetaJob>
{
    public Task HandleAsync(BetaJob job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}

public sealed class CrossAssemblyJobHandler : IJobHandler<CrossAssemblyJob>
{
    public Task HandleAsync(CrossAssemblyJob job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}

public sealed record BetaPing : IJob;

public sealed record BetaPong : IJob;

/// <summary>One handler class for two job types.</summary>
public sealed class PingPongHandler : IJobHandler<BetaPing>, IJobHandler<BetaPong>
{
    public Task HandleAsync(BetaPing job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;

    public Task HandleAsync(BetaPong job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
