using Bellhop.Execution;
using Bellhop.Storage;

namespace Bellhop.Jobs;

/// <summary>
/// A stored job as it was when it was read, without its payload, parameters or other detail, so a list of many jobs
/// stays cheap to read whatever the jobs carry. <see cref="IJobStore.GetJobAsync"/> reads the whole job.
/// </summary>
/// <remarks>Each property has the meaning and value of the <see cref="JobInfo"/> property of the same name.</remarks>
public sealed class JobSummary
{
    /// <summary>Gets the job's id.</summary>
    public required JobId Id { get; init; }

    /// <summary>Gets the job's stable name, the identity it is stored under.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the job's state.</summary>
    public required JobState State { get; init; }

    /// <summary>Gets the queue the job is in.</summary>
    public required string Queue { get; init; }

    /// <summary>Gets the job's priority within its queue.</summary>
    public int Priority { get; init; }

    /// <summary>Gets when the job was stored, by the store's clock.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets the time the job was scheduled for, by the store's clock; null for a job that was enqueued without a time.</summary>
    public DateTimeOffset? ScheduledAt { get; init; }

    /// <summary>Gets when a failed job is enqueued again, by the store's clock; null when it is not waiting for a retry.</summary>
    public DateTimeOffset? RetryAt { get; init; }

    /// <summary>Gets the number of the job's latest attempt, counted when a worker claims it; 0 before its first claim.</summary>
    public int Attempt { get; init; }

    /// <summary>Gets how many attempts the job gets in all, as it was stored when the job was created; 5 when not set.</summary>
    public int MaxAttempts { get; init; } = RetryBackoff.DefaultMaxAttempts;

    /// <summary>Gets the id of the job whose execution created this one; null for a job created outside any execution.</summary>
    public JobId? ParentId { get; init; }

    /// <summary>
    /// Gets the latest progress the job's handler reported; null when none was ever reported. A store that does not read
    /// progress for lists leaves it null.
    /// </summary>
    public JobProgress? Progress { get; init; }
}
