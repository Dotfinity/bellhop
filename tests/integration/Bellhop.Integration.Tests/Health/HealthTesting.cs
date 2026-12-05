using Bellhop.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Health;

/// <summary>
/// Counts the failed attempts (OnFailed, or OnDeadLettered for the last one) and the dead letters. The worker raises
/// these after it has counted the attempt for the health check, so a test that waits for them sees the check's count.
/// </summary>
public sealed class FailureCounter : IJobEvents
{
    private int _failed;
    private int _deadLettered;

    public int Failed => Volatile.Read(ref _failed);

    public int DeadLettered => Volatile.Read(ref _deadLettered);

    public Task OnFailed(JobEvent jobEvent, CancellationToken ct)
    {
        Interlocked.Increment(ref _failed);
        return Task.CompletedTask;
    }

    public Task OnDeadLettered(JobEvent jobEvent, CancellationToken ct)
    {
        Interlocked.Increment(ref _failed);
        Interlocked.Increment(ref _deadLettered);
        return Task.CompletedTask;
    }
}

internal static class HealthTesting
{
    public const string Name = "bellhop";

    /// <summary>Registers the Bellhop health check under its default name, as an application would.</summary>
    public static BellhopBuilder AddHealthCheck(this BellhopBuilder bellhop)
    {
        bellhop.Services.AddHealthChecks().AddBellhopHealthCheck();
        return bellhop;
    }

    public static BellhopBuilder AddFailureCounter(this BellhopBuilder bellhop, FailureCounter counter)
    {
        bellhop.Services.AddSingleton<IJobEvents>(counter);
        return bellhop;
    }

    /// <summary>One run of the Bellhop health check, through the health check service.</summary>
    public static async Task<HealthReportEntry> CheckHealthAsync(this JobNode node) =>
        (await node.Host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(TestContext.Current.CancellationToken))
            .Entries[Name];

    /// <summary>Runs the check <paramref name="runs"/> times and gives the statuses in order.</summary>
    public static async Task<IReadOnlyList<HealthStatus>> CheckHealthAsync(this JobNode node, int runs)
    {
        var statuses = new List<HealthStatus>();
        for (var i = 0; i < runs; i++)
        {
            statuses.Add((await node.CheckHealthAsync()).Status);
        }

        return statuses;
    }

    /// <summary>Runs the check HealthyAfterPasses times on a node whose checks pass, and checks that it reports Healthy.</summary>
    public static async Task BecomeHealthyAsync(this JobNode node)
    {
        var passes = node.Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.HealthyAfterPasses;
        var statuses = await node.CheckHealthAsync(passes);
        statuses[^1].Should().Be(HealthStatus.Healthy, $"every check passed on {passes} runs in a row, so far {string.Join(", ", statuses)}");
    }

    /// <summary>Waits for the worker node's first heartbeat, so the node counts itself among the live worker nodes.</summary>
    public static Task FirstHeartbeatAsync(this JobNode node) =>
        Eventually.Async(() => node.Store.HeartbeatCalls > 0, "the worker node sent its first heartbeat");
}
