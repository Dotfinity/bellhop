namespace Bellhop.Storage;

/// <summary>
/// Which dead-lettered jobs <see cref="IJobStore.QueryDeadLetteredJobsAsync"/> reads: those that match every criterion
/// given. A query with no criterion matches every dead-lettered job.
/// </summary>
public sealed class DeadLetterQuery
{
    /// <summary>Creates the query.</summary>
    /// <param name="names">The stored job names a job may have, compared ordinally; null for any name.</param>
    /// <param name="queue">The queue a job must be in, compared ordinally; null for any queue.</param>
    /// <param name="tag">
    /// The value a job must be filed under in the <see cref="IJobIndex.TagIndex"/> index, compared ordinally; null for any.
    /// </param>
    /// <param name="deadLetteredFrom">The earliest time a job may have been dead-lettered, inclusive; null for no bound.</param>
    /// <param name="deadLetteredBefore">The time a job must have been dead-lettered before, exclusive; null for no bound.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="names"/> is empty or holds a name that no store keeps; <paramref name="queue"/> is not a queue name
    /// every store keeps; <paramref name="tag"/> is not a value the index keeps; or <paramref name="deadLetteredFrom"/> is
    /// not earlier than <paramref name="deadLetteredBefore"/>.
    /// </exception>
    public DeadLetterQuery(
        IReadOnlyCollection<string>? names = null,
        string? queue = null,
        string? tag = null,
        DateTimeOffset? deadLetteredFrom = null,
        DateTimeOffset? deadLetteredBefore = null)
    {
        if (names is not null)
        {
            if (names.Count == 0)
            {
                throw new ArgumentException("The names are empty, so no job could match; pass null for any name.", nameof(names));
            }

            foreach (var name in names)
            {
                ArgumentNullException.ThrowIfNull(name, nameof(names));
                if (NewJob.FindIdentifierProblem(name, NewJob.MaxNameLength) is { } problem)
                {
                    throw new ArgumentException($"A name is not one every store keeps. {problem}", nameof(names));
                }
            }

            Names = [.. names];
        }

        if (queue is not null && NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is { } queueProblem)
        {
            throw new ArgumentException($"The queue is not one every store keeps. {queueProblem}", nameof(queue));
        }

        if (tag is not null && StoreText.FindProblem(tag, IJobIndex.MaxValueLength, allowBlank: true) is { } tagProblem)
        {
            throw new ArgumentException($"The tag is not a value the index keeps. {tagProblem}", nameof(tag));
        }

        if (deadLetteredFrom >= deadLetteredBefore)
        {
            throw new ArgumentException(
                $"The time range starts at {deadLetteredFrom:O}, which is not earlier than its end {deadLetteredBefore:O}, so no job could match.",
                nameof(deadLetteredFrom));
        }

        Queue = queue;
        Tag = tag;
        DeadLetteredFrom = deadLetteredFrom?.ToUniversalTime();
        DeadLetteredBefore = deadLetteredBefore?.ToUniversalTime();
    }

    /// <summary>Gets the stored job names a job may have; null for any name.</summary>
    public IReadOnlyList<string>? Names { get; }

    /// <summary>Gets the queue a job must be in; null for any queue.</summary>
    public string? Queue { get; }

    /// <summary>Gets the value a job must be filed under in the <see cref="IJobIndex.TagIndex"/> index; null for any.</summary>
    public string? Tag { get; }

    /// <summary>
    /// Gets the earliest time, with a zero offset, a job may have entered <see cref="Jobs.JobState.DeadLettered"/>, as its
    /// latest transition records it; null for no bound.
    /// </summary>
    public DateTimeOffset? DeadLetteredFrom { get; }

    /// <summary>
    /// Gets the time, with a zero offset, a job must have entered <see cref="Jobs.JobState.DeadLettered"/> before; null
    /// for no bound.
    /// </summary>
    public DateTimeOffset? DeadLetteredBefore { get; }
}
