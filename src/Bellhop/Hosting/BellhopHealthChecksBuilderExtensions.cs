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
    /// <param name="timeout">
    /// How long a run waits for the store before it reports the node Unhealthy as a store that did not answer; no limit by
    /// default. The check keeps this time itself, on the node's TimeProvider, rather than leaving it to the health check
    /// service, so that a run its caller cancels (an aborted probe, a stopping host) is told apart: that run throws and
    /// does not count.
    /// </param>
    /// <returns>The health checks.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is zero or negative and not infinite.</exception>
    public static IHealthChecksBuilder AddBellhopHealthCheck(
        this IHealthChecksBuilder builder,
        string name = "bellhop",
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (timeout is { } limit && limit <= TimeSpan.Zero && limit != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), limit, "The timeout must be positive, or infinite for no limit.");
        }

        builder.Services.TryAddSingleton<BellhopHealthCheck>();
        return builder.Add(new HealthCheckRegistration(name, services => Create(services, timeout), HealthStatus.Unhealthy, tags));
    }

    // The one instance holds the node's health across runs, so the health check service must not create one per run.
    // The health check service lets a factory's exception escape the whole report, so a host without AddBellhop gets a
    // check that reports the mistake as Unhealthy instead.
    private static IHealthCheck Create(IServiceProvider services, TimeSpan? timeout)
    {
        if (services.GetService<BellhopRegistration>() is null)
        {
            return new MissingBellhopHealthCheck();
        }

        var check = services.GetRequiredService<BellhopHealthCheck>();
        return timeout is { } limit ? new TimeLimitedHealthCheck(check, limit) : check;
    }
}
