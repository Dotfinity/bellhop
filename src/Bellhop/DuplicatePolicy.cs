namespace Bellhop;

/// <summary>What happens when a job is created with a unique key that an active job already holds.</summary>
public enum DuplicatePolicy
{
    /// <summary>Create nothing and return the existing job's id.</summary>
    Ignore = 0,

    /// <summary>Create nothing and fail the call.</summary>
    Error = 1,

    /// <summary>Move the existing scheduled job to the new time; behaves like <see cref="Ignore"/> otherwise.</summary>
    ReplaceSchedule = 2,
}
