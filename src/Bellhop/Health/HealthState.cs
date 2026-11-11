using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Bellhop.Health;

/// <summary>
/// The node's health between runs of the health check, and the rule that moves it on by one run. A node starts
/// Unhealthy, leaves Unhealthy only through Degraded, and reports Healthy only after enough passing runs in a row, so
/// the status does not flap near a threshold.
/// </summary>
/// <param name="Status">The status the last run reported.</param>
/// <param name="Passes">The passing runs in a row so far, at most the number needed.</param>
internal readonly record struct HealthState(HealthStatus Status, int Passes)
{
    /// <summary>A node that has just started: Unhealthy, with no passing run yet.</summary>
    public static HealthState Initial => new(HealthStatus.Unhealthy, 0);

    /// <summary>
    /// The state after one run. The checks that report Unhealthy decide first; an Unhealthy node whose checks all pass
    /// becomes Degraded whatever the thresholds say; otherwise an exceeded threshold makes the node Degraded. A run in
    /// which every check passes counts, including the one that left Unhealthy, and a Degraded node becomes Healthy on
    /// the run that brings the count to <paramref name="healthyAfterPasses"/>.
    /// </summary>
    /// <param name="unhealthy">Whether a check that reports Unhealthy failed on this run.</param>
    /// <param name="degraded">Whether a threshold that reports Degraded was exceeded on this run.</param>
    /// <param name="healthyAfterPasses">The passing runs in a row a Degraded node needs to report Healthy; at least 1.</param>
    public HealthState Next(bool unhealthy, bool degraded, int healthyAfterPasses)
    {
        if (unhealthy)
        {
            return new(HealthStatus.Unhealthy, 0);
        }

        var passes = Math.Min(Passes + 1, healthyAfterPasses);
        if (Status == HealthStatus.Unhealthy)
        {
            return new(HealthStatus.Degraded, degraded ? 0 : passes);
        }

        if (degraded)
        {
            return new(HealthStatus.Degraded, 0);
        }

        var recovered = Status == HealthStatus.Degraded && passes >= healthyAfterPasses;
        return new(recovered ? HealthStatus.Healthy : Status, passes);
    }
}
