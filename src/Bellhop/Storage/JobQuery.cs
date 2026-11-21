using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// Which jobs <see cref="IJobStore.QueryJobsAsync"/> reads: those that match every criterion given. A query with no
/// criterion matches every job.
/// </summary>
public sealed class JobQuery
{
    /// <summary>Creates the query.</summary>
    /// <param name="state">The state a job must be in; null for any state.</param>
    /// <param name="names">The stored job names a job may have, compared ordinally; null for any name.</param>
    /// <param name="queue">The queue a job must be in, compared ordinally; null for any queue.</param>
    /// <param name="tag">
    /// The value a job must be filed under in the <see cref="IJobIndex.TagIndex"/> index, compared ordinally; null for any.
    /// </param>
    /// <param name="correlationId">
    /// The value a job must be filed under in the <see cref="IJobIndex.CorrelationIdIndex"/> index, compared ordinally;
    /// null for any.
    /// </param>
    /// <param name="parentId">The id of the job a job must have been created by; null for any parent or none.</param>
    /// <param name="createdFrom">The earliest time a job may have been created, inclusive; null for no bound.</param>
    /// <param name="createdBefore">The time a job must have been created before, exclusive; null for no bound.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="state"/> is not a defined state.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="names"/> is empty or holds a name that no store keeps; <paramref name="queue"/> is not a queue name
    /// every store keeps; <paramref name="tag"/> or <paramref name="correlationId"/> is not a value the index keeps; or
    /// <paramref name="createdFrom"/> is not earlier than <paramref name="createdBefore"/>.
    /// </exception>
    public JobQuery(
        JobState? state = null,
        IReadOnlyCollection<string>? names = null,
        string? queue = null,
        string? tag = null,
        string? correlationId = null,
        JobId? parentId = null,
        DateTimeOffset? createdFrom = null,
        DateTimeOffset? createdBefore = null)
    {
        if (state is { } given && !Enum.IsDefined(given))
        {
            throw new ArgumentOutOfRangeException(nameof(state), "The state is not a defined job state.");
        }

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

        if (correlationId is not null
            && StoreText.FindProblem(correlationId, IJobIndex.MaxValueLength, allowBlank: true) is { } correlationProblem)
        {
            throw new ArgumentException(
                $"The correlation id is not a value the index keeps. {correlationProblem}", nameof(correlationId));
        }

        if (createdFrom >= createdBefore)
        {
            throw new ArgumentException(
                $"The time range starts at {createdFrom:O}, which is not earlier than its end {createdBefore:O}, so no job could match.",
                nameof(createdFrom));
        }

        State = state;
        Queue = queue;
        Tag = tag;
        CorrelationId = correlationId;
        ParentId = parentId;
        CreatedFrom = createdFrom?.ToUniversalTime();
        CreatedBefore = createdBefore?.ToUniversalTime();
    }

    /// <summary>Gets the state a job must be in; null for any state.</summary>
    public JobState? State { get; }

    /// <summary>Gets the stored job names a job may have; null for any name.</summary>
    public IReadOnlyList<string>? Names { get; }

    /// <summary>Gets the queue a job must be in; null for any queue.</summary>
    public string? Queue { get; }

    /// <summary>Gets the value a job must be filed under in the <see cref="IJobIndex.TagIndex"/> index; null for any.</summary>
    public string? Tag { get; }

    /// <summary>
    /// Gets the value a job must be filed under in the <see cref="IJobIndex.CorrelationIdIndex"/> index; null for any.
    /// </summary>
    public string? CorrelationId { get; }

    /// <summary>Gets the id a job's <see cref="JobInfo.ParentId"/> must equal; null for any parent or none.</summary>
    public JobId? ParentId { get; }

    /// <summary>
    /// Gets the earliest <see cref="JobInfo.CreatedAt"/>, with a zero offset, a job may have; null for no bound.
    /// </summary>
    public DateTimeOffset? CreatedFrom { get; }

    /// <summary>
    /// Gets the time, with a zero offset, a job's <see cref="JobInfo.CreatedAt"/> must be before; null for no bound.
    /// </summary>
    public DateTimeOffset? CreatedBefore { get; }
}
