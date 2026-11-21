namespace Bellhop.Scheduling;

/// <summary>Why <see cref="IRecurringJobManager"/> refused a call; see <see cref="RecurringJobRejectedException.Reason"/>.</summary>
public enum RecurringJobRejection
{
    /// <summary>An add named a recurring job that is already stored, of any origin.</summary>
    NameTaken = 0,

    /// <summary>The job is defined in code and not marked AllowRuntimeOverride, so its definition cannot be edited.</summary>
    DefinedInCode = 1,

    /// <summary>The job is defined in configuration and not marked AllowRuntimeOverride, so its definition cannot be edited at runtime.</summary>
    DefinedInConfiguration = 2,

    /// <summary>The job is defined in code or configuration and not orphaned, so removing it would only last until the next start.</summary>
    WouldBeRecreated = 3,

    /// <summary>No recurring job with the name is stored.</summary>
    NotFound = 4,

    /// <summary>The job is orphaned: no running worker node declares it, and it changes only when one does again, or when it is removed.</summary>
    Orphaned = 5,

    /// <summary>The job changed after the call read it, so the call changed nothing; read it again and decide anew.</summary>
    Changed = 6,
}
