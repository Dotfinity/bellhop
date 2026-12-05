using System.Globalization;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// Whether the jobs of a schedule-to-start run were stored before they were due. A schedule call that returns at or
/// after its job's due instant hands Bellhop a job that is already late, so that job's lag measures the harness.
/// </summary>
public static class ScheduleLeads
{
    /// <summary>
    /// Why the lags cannot stand, or null when every measured job's schedule call returned before its due instant.
    /// </summary>
    /// <param name="leads">For each job in order, its due instant minus the return of its schedule call.</param>
    /// <param name="warmUp">The leading jobs discarded as warm-up, whose leads do not matter.</param>
    public static string? LateScheduling(IReadOnlyList<TimeSpan> leads, int warmUp)
    {
        ArgumentNullException.ThrowIfNull(leads);
        ArgumentOutOfRangeException.ThrowIfNegative(warmUp);
        var late = leads.Skip(warmUp).Count(lead => lead <= TimeSpan.Zero);
        return late == 0
            ? null
            : string.Create(
                CultureInfo.InvariantCulture,
                $"the harness scheduled {late} measured jobs at or after their due instant, so their lags measure the harness rather than Bellhop");
    }

    /// <summary>The smallest lead of the measured jobs, or null when there are none.</summary>
    public static TimeSpan? MinimumMeasured(IReadOnlyList<TimeSpan> leads, int warmUp)
    {
        ArgumentNullException.ThrowIfNull(leads);
        ArgumentOutOfRangeException.ThrowIfNegative(warmUp);
        return leads.Count > warmUp ? leads.Skip(warmUp).Min() : null;
    }
}
