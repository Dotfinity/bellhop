namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.CreateJobAsync"/> did with a job.</summary>
public enum JobCreationOutcome
{
    /// <summary>The job was stored under a new id.</summary>
    Created = 0,

    /// <summary>
    /// An active job held the job's unique key, so nothing was stored and the active job was left as it was.
    /// </summary>
    Duplicate = 1,

    /// <summary>
    /// A scheduled job held the job's unique key and the job asked for <see cref="DuplicatePolicy.ReplaceSchedule"/> with
    /// a time or a delay, so nothing was stored and only the scheduled job's scheduledAt moved to the requested time.
    /// </summary>
    Rescheduled = 2,
}
