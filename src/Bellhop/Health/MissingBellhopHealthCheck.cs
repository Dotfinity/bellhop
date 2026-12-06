using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Bellhop.Health;

/// <summary>
/// What AddBellhopHealthCheck runs on a host without AddBellhop: it reports Unhealthy, saying to call AddBellhop, so the
/// mistake shows in the health report rather than failing the whole report.
/// </summary>
internal sealed class MissingBellhopHealthCheck : IHealthCheck
{
    private const string _message = "The Bellhop health check needs Bellhop: call services.AddBellhop(...) as well as AddBellhopHealthCheck().";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(HealthCheckResult.Unhealthy(_message, new InvalidOperationException(_message)));
}
