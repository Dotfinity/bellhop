namespace Bellhop.Scheduling;

/// <summary>What was done about an occurrence of a recurring job, as its overlap policy decided.</summary>
public enum RecurringOccurrenceState
{
    /// <summary>The occurrence waits for the earlier occurrences to finish, under the overlap policy Queue; it has no job yet.</summary>
    Waiting = 0,

    /// <summary>The occurrence's job was enqueued.</summary>
    Started = 1,

    /// <summary>The occurrence started nothing and never will; its skip reason says why.</summary>
    Skipped = 2,
}
