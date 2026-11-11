namespace Bellhop.Scheduling;

/// <summary>The state of a stored recurring job.</summary>
public enum RecurringJobState
{
    /// <summary>The job occurs on its schedule.</summary>
    Active = 0,

    /// <summary>An operator paused the job; it creates no occurrence until it is resumed.</summary>
    Paused = 1,

    /// <summary>
    /// The job is declared in code, but no running worker node declares it. It is kept, creates no occurrence, and
    /// returns to the state it had before when a running worker node declares it again.
    /// </summary>
    Orphaned = 2,
}
