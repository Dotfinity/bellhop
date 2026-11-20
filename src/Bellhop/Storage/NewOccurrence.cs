using Bellhop.Scheduling;

namespace Bellhop.Storage;

/// <summary>
/// An occurrence of a recurring job for <see cref="IJobStore.CreateOccurrenceAsync"/> to create and decide: the overlap
/// policy that decides it and the job it enqueues if it starts.
/// </summary>
public sealed class NewOccurrence
{
    /// <summary>Creates the request.</summary>
    /// <param name="recurringJobName">The name of the recurring job the occurrence belongs to.</param>
    /// <param name="job">
    /// The job the occurrence enqueues when it starts, at once or after waiting: with neither a time nor a delay, since
    /// it is enqueued when it starts, and with no unique key.
    /// </param>
    /// <param name="overlapPolicy">The recurring job's overlap policy, which decides the occurrence.</param>
    /// <param name="maxQueuedOccurrences">
    /// How many of the recurring job's occurrences may wait at once under <see cref="OverlapPolicy.Queue"/>, at least 1.
    /// </param>
    /// <param name="scheduledFor">The instant the occurrence is for; null for the store's time when it is created.</param>
    /// <exception cref="ArgumentNullException"><paramref name="recurringJobName"/> or <paramref name="job"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The name is not one every store can keep, or the job has a time, a delay or a unique key.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="overlapPolicy"/> is not a defined value, or <paramref name="maxQueuedOccurrences"/> is less than 1.
    /// </exception>
    public NewOccurrence(
        string recurringJobName, NewJob job, OverlapPolicy overlapPolicy, int maxQueuedOccurrences = 1, DateTimeOffset? scheduledFor = null)
    {
        ArgumentNullException.ThrowIfNull(recurringJobName);
        ArgumentNullException.ThrowIfNull(job);
        if (NewJob.FindIdentifierProblem(recurringJobName, NewJob.MaxNameLength) is { } problem)
        {
            throw new ArgumentException($"The recurring job name is not valid. {problem}", nameof(recurringJobName));
        }

        if (job.ScheduledAt is not null || job.Delay is not null)
        {
            throw new ArgumentException("An occurrence's job is enqueued when the occurrence starts, so it has no time or delay.", nameof(job));
        }

        if (job.UniqueKey is not null)
        {
            throw new ArgumentException("An occurrence's job has no unique key.", nameof(job));
        }

        if (!Enum.IsDefined(overlapPolicy))
        {
            throw new ArgumentOutOfRangeException(nameof(overlapPolicy), overlapPolicy, "The overlap policy is not a defined value.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxQueuedOccurrences, 1);

        RecurringJobName = recurringJobName;
        Job = job;
        OverlapPolicy = overlapPolicy;
        MaxQueuedOccurrences = maxQueuedOccurrences;
        ScheduledFor = scheduledFor?.ToUniversalTime();
    }

    /// <summary>Gets the name of the recurring job the occurrence belongs to.</summary>
    public string RecurringJobName { get; }

    /// <summary>Gets the job the occurrence enqueues when it starts.</summary>
    public NewJob Job { get; }

    /// <summary>Gets the overlap policy that decides the occurrence.</summary>
    public OverlapPolicy OverlapPolicy { get; }

    /// <summary>Gets how many occurrences may wait at once under <see cref="OverlapPolicy.Queue"/>.</summary>
    public int MaxQueuedOccurrences { get; }

    /// <summary>Gets the instant the occurrence is for, in UTC; null for the store's time when it is created.</summary>
    public DateTimeOffset? ScheduledFor { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(NewOccurrence)} of {RecurringJobName} ({OverlapPolicy}, job {Job.Name})";
}
