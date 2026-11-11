namespace Bellhop.Scheduling;

/// <summary>What happens to a recurring job declared in code once no running worker node declares it.</summary>
public enum OrphanPolicy
{
    /// <summary>
    /// The default: the job is kept and marked orphaned, which pauses it, and it returns to its earlier state when a
    /// running worker node declares it again.
    /// </summary>
    Orphan = 0,

    /// <summary>The job's definition is removed.</summary>
    Delete = 1,
}
