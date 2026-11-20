using Bellhop.Storage;

namespace Bellhop.Jobs;

/// <summary>
/// Which dead-lettered jobs <see cref="IJobClient.RequeueDeadLetteredAsync"/> requeues: those that match every
/// criterion set. At least one must be set, so a filter left empty by mistake never requeues every dead letter.
/// </summary>
/// <remarks>
/// Names, queues and tags are compared ordinally, exactly as given. The time range applies to when each job was
/// dead-lettered, by the store's clock: <see cref="DeadLetteredFrom"/> is inclusive and <see cref="DeadLetteredBefore"/>
/// exclusive, and either may be left unset. To requeue every dead letter, set <see cref="DeadLetteredFrom"/> to
/// <see cref="DateTimeOffset.MinValue"/>.
/// </remarks>
public sealed record DeadLetterFilter
{
    /// <summary>
    /// Gets the job name to match, or null for any. A name or alias that a job type registered on this node declares
    /// with [JobName] matches that name and all its aliases, since they are the same job.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>Gets the queue to match, or null for any.</summary>
    public string? Queue { get; init; }

    /// <summary>Gets a tag the job must have, as it was set on the job, or null for any.</summary>
    public string? Tag { get; init; }

    /// <summary>Gets the earliest time a matching job was dead-lettered, inclusive, or null for no bound.</summary>
    public DateTimeOffset? DeadLetteredFrom { get; init; }

    /// <summary>Gets the time a matching job was dead-lettered before, exclusive, or null for no bound.</summary>
    public DateTimeOffset? DeadLetteredBefore { get; init; }

    /// <summary>The problem with the filter, or null when it can be used. It never quotes a value.</summary>
    internal string? FindProblem()
    {
        if (Name is null && Queue is null && Tag is null && DeadLetteredFrom is null && DeadLetteredBefore is null)
        {
            return "No criterion is set; set at least one of Name, Queue, Tag, DeadLetteredFrom or DeadLetteredBefore.";
        }

        if (Name is not null && NewJob.FindIdentifierProblem(Name, NewJob.MaxNameLength) is { } nameProblem)
        {
            return $"{nameof(Name)} is not a valid job name. {nameProblem}";
        }

        if (Queue is not null && NewJob.FindIdentifierProblem(Queue, NewJob.MaxQueueLength) is { } queueProblem)
        {
            return $"{nameof(Queue)} is not a valid queue name. {queueProblem}";
        }

        if (Tag is not null && StoreText.FindProblem(Tag, IJobIndex.MaxValueLength, allowBlank: true) is { } tagProblem)
        {
            return $"{nameof(Tag)} is not a valid tag. {tagProblem}";
        }

        return DeadLetteredFrom >= DeadLetteredBefore
            ? $"{nameof(DeadLetteredFrom)} is not earlier than {nameof(DeadLetteredBefore)}, so no job could match."
            : null;
    }
}
