namespace Bellhop.Scheduling;

/// <summary>What a recurring job's trigger does with due instants it missed.</summary>
public enum MisfirePolicy
{
    /// <summary>The default: one catch-up run for all the missed instants together.</summary>
    RunOnce = 0,

    /// <summary>No catch-up: the missed instants are dropped and the job waits for its next future occurrence.</summary>
    Skip = 1,

    /// <summary>One run per missed instant, keeping only the most recent of them, up to a maximum the on-time runs count toward.</summary>
    RunAll = 2,
}
