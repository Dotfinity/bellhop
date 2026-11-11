using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Bellhop.Health;

/// <summary>
/// What a registration given a timeout runs: the node's one <see cref="BellhopHealthCheck"/>, with that registration's
/// time limit for the store's answers.
/// </summary>
internal sealed class TimeLimitedHealthCheck(BellhopHealthCheck check, TimeSpan timeout) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        check.CheckHealthAsync(timeout, cancellationToken);
}
