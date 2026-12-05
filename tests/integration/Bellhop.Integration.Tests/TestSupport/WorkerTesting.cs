using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.TestSupport;

/// <summary>A job whose handler waits until the test releases its number, and throws when asked.</summary>
public sealed record WaitJob(int Number, bool Throw = false) : IJob;

/// <summary>A job whose handler throws at once.</summary>
public sealed record FailingJob : IJob;

/// <summary>A job registered under a name with an alias, so a job stored under the alias can be claimed.</summary>
[JobName("reports.build", Aliases = ["build-report"])]
public sealed record ReportJob : IJob;

public sealed class WaitJobHandler : IJobHandler<WaitJob>
{
    private readonly WaitGate _gate;

    public WaitJobHandler(WaitGate gate)
    {
        _gate = gate;
        gate.HandlerConstructed();
    }

    public async Task HandleAsync(WaitJob job, JobContext ctx, CancellationToken ct)
    {
        _gate.Enter(job.Number, ctx);
        try
        {
            await _gate.WaitAsync(job.Number);
            if (job.Throw)
            {
                throw new InvalidOperationException($"wait job {job.Number} fails");
            }
        }
        finally
        {
            _gate.Exit(job.Number);
        }
    }
}

public sealed class FailingJobHandler : IJobHandler<FailingJob>
{
    public Task HandleAsync(FailingJob job, JobContext ctx, CancellationToken ct) => throw new InvalidOperationException("the failing job fails");
}

public sealed class ReportJobHandler(WaitGate gate) : IJobHandler<ReportJob>
{
    public Task HandleAsync(ReportJob job, JobContext ctx, CancellationToken ct)
    {
        gate.Enter(-1, ctx);
        gate.Exit(-1);
        return Task.CompletedTask;
    }
}

internal static class WorkerTesting
{
    /// <summary>Registers the wait, failing and alias jobs on a node, with its own gate.</summary>
    public static BellhopBuilder AddWaitJobs(this BellhopBuilder bellhop, WaitGate gate)
    {
        bellhop.Services.AddSingleton(gate);
        return bellhop
            .AddJob<WaitJob, WaitJobHandler>()
            .AddJob<FailingJob, FailingJobHandler>()
            .AddJob<ReportJob, ReportJobHandler>();
    }

    /// <summary>
    /// Moves the node's clock on by <paramref name="step"/> (its PollInterval by default) until the condition holds,
    /// so the worker's polls and heartbeats keep coming.
    /// </summary>
    public static Task RunUntilAsync(this JobNode node, Func<bool> condition, string what, TimeSpan? step = null, Action? meanwhile = null) =>
        Eventually.Async(condition, what, () =>
        {
            node.Clock.Advance(step ?? node.PollInterval);
            meanwhile?.Invoke();
        });
}
