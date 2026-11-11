using Bellhop;
using Bellhop.Health;
using Bellhop.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

#pragma warning disable IDE0130 // In the namespace it extends, so AddBellhopHealthCheck needs no using.
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the Bellhop health check with the health check service.</summary>
public static class BellhopHealthChecksBuilderExtensions
{
    /// <summary>
    /// Adds the Bellhop health check, which reports this node Healthy, Degraded or Unhealthy. It needs AddBellhop, and
    /// takes its thresholds from the Bellhop options (<see cref="BellhopOptions.SchedulingLagThreshold"/>,
    /// <see cref="BellhopOptions.MinNodesAlive"/>, <see cref="BellhopOptions.HealthyAfterPasses"/> and the others).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The node starts Unhealthy, and reports Healthy only after <see cref="BellhopOptions.HealthyAfterPasses"/> passing
    /// runs in a row, so map it to readiness rather than liveness: an orchestrator that restarts on Unhealthy would
    /// restart a node that is only waiting for its store.
    /// </para>
    /// <para>
    /// Each time the health check service runs the check counts as one run, so run it from one endpoint or publisher:
    /// two probes on one node count passing runs twice as fast.
    /// </para>
    /// </remarks>
    /// <param name="builder">The application's health checks.</param>
    /// <param name="name">The registration's name; "bellhop" by default.</param>
    /// <param name="tags">Tags to filter the check by, such as "ready"; none by default.</param>
    /// <param name="timeout">How long a run may take before the health check service gives up on it; no limit by default.</param>
    /// <returns>The health checks.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
    public static IHealthChecksBuilder AddBellhopHealthCheck(
        this IHealthChecksBuilder builder,
        string name = "bellhop",
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        builder.Services.TryAddSingleton<BellhopHealthCheck>();
        return builder.Add(new HealthCheckRegistration(name, Create, HealthStatus.Unhealthy, tags, timeout));
    }

    // The one instance holds the node's health across runs, so the health check service must not create one per run.
    // The health check service lets a factory's exception escape the whole report, so a host without AddBellhop gets a
    // check that reports the mistake as Unhealthy instead.
    private static IHealthCheck Create(IServiceProvider services) =>
        services.GetService<BellhopRegistration>() is null
            ? new MissingBellhopHealthCheck()
            : services.GetRequiredService<BellhopHealthCheck>();
}
