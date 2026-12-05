namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>Decides a measure's verdict.</summary>
public static class Verdicts
{
    /// <summary>
    /// Incomplete when a job enqueued did not run or there is no value; otherwise Pass when the value meets the bound
    /// and Fail when it does not.
    /// </summary>
    public static Verdict Judge(JobTally jobs, double? value, Bound bound)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(bound);
        if (!jobs.AllExecuted || value is not { } measured)
        {
            return Verdict.Incomplete;
        }

        return bound.IsMet(measured) ? Verdict.Pass : Verdict.Fail;
    }
}
