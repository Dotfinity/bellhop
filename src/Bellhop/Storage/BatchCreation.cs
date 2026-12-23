using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.CreateBatchAsync"/> did.</summary>
public sealed class BatchCreation
{
    /// <summary>Creates the result.</summary>
    /// <param name="batchId">The new batch's id.</param>
    /// <param name="state">The state the batch was stored in.</param>
    /// <param name="members">One creation per member, in order.</param>
    /// <param name="continuations">One creation per batch continuation, in order.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="batchId"/>, <paramref name="members"/> or <paramref name="continuations"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="state"/> is not a defined value.</exception>
    public BatchCreation(string batchId, BatchState state, IReadOnlyList<JobCreation> members, IReadOnlyList<JobCreation> continuations)
    {
        ArgumentNullException.ThrowIfNull(batchId);
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(continuations);
        if (!Enum.IsDefined(state))
        {
            throw new ArgumentException($"The state {state} is not a defined value.", nameof(state));
        }

        BatchId = batchId;
        State = state;
        Members = members;
        Continuations = continuations;
    }

    /// <summary>Gets the new batch's id.</summary>
    public string BatchId { get; }

    /// <summary>
    /// Gets the state the batch was stored in: <see cref="BatchState.Open"/>, or <see cref="BatchState.Succeeded"/> when
    /// no member was created.
    /// </summary>
    public BatchState State { get; }

    /// <summary>
    /// Gets one creation for each member, in order: <see cref="JobCreationOutcome.Created"/> with the state it was stored
    /// in, or <see cref="JobCreationOutcome.Duplicate"/> with the id of the job that holds its key, which is no member.
    /// </summary>
    public IReadOnlyList<JobCreation> Members { get; }

    /// <summary>Gets one creation for each batch continuation, in order, as <see cref="Members"/> has.</summary>
    public IReadOnlyList<JobCreation> Continuations { get; }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{nameof(BatchCreation)} {BatchId} {State} ({Members.Count} members, {Continuations.Count} continuations)";
}
