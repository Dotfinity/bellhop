namespace Bellhop.Jobs;

/// <summary>A stored batch (<see cref="IJobClient.CreateBatchAsync"/>) as it was when it was read.</summary>
public sealed class BatchInfo
{
    /// <summary>The longest batch name, in UTF-16 characters, that every store must keep.</summary>
    public const int MaxNameLength = 200;

    /// <summary>
    /// Gets the batch's id, chosen by the store. Its members, and its batch continuations, carry it as
    /// <see cref="JobInfo.BatchId"/>, and a member's handler reads it from <see cref="JobContext.BatchId"/>.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>Gets the name the batch was created with: a label, which other batches may share.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the batch's state.</summary>
    public required BatchState State { get; init; }

    /// <summary>Gets when the batch was stored, by the store's clock.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// Gets how many members the batch was created with: the jobs it waits for. A job not created because another held
    /// its unique key is not one. It never changes, also when members are deleted or removed.
    /// </summary>
    public required int MemberCount { get; init; }

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(BatchInfo)} {Id} \"{Name}\" {State} ({MemberCount} members)";
}
