using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.CreateBatchAsync"/> did.</summary>
public sealed class BatchCreation
{
    /// <summary>Creates the result.</summary>
    /// <param name="batchId">The new batch's id; null when the call stored nothing.</param>
    /// <param name="state">The state the batch was stored in; null exactly when <paramref name="batchId"/> is.</param>
    /// <param name="members">One creation per member decided, in order.</param>
    /// <param name="continuations">One creation per batch continuation decided, in order.</param>
    /// <exception cref="ArgumentNullException"><paramref name="members"/> or <paramref name="continuations"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// Only one of <paramref name="batchId"/> and <paramref name="state"/> is given, or <paramref name="state"/> is not a
    /// defined value.
    /// </exception>
    public BatchCreation(string? batchId, BatchState? state, IReadOnlyList<JobCreation> members, IReadOnlyList<JobCreation> continuations)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(continuations);
        if ((batchId is null) != (state is null))
        {
            throw new ArgumentException("A batch id and a state are given together, for a stored batch, or neither is.", nameof(state));
        }

        if (state is { } given && !Enum.IsDefined(given))
        {
            throw new ArgumentException($"The state {given} is not a defined value.", nameof(state));
        }

        BatchId = batchId;
        State = state;
        Members = members;
        Continuations = continuations;
    }

    /// <summary>
    /// Gets the new batch's id; null when a member or continuation under <see cref="DuplicatePolicy.Error"/> found its
    /// unique key held, so nothing was stored.
    /// </summary>
    public string? BatchId { get; }

    /// <summary>
    /// Gets the state the batch was stored in: <see cref="BatchState.Open"/>, or <see cref="BatchState.Succeeded"/> when
    /// no member was created; null when nothing was stored.
    /// </summary>
    public BatchState? State { get; }

    /// <summary>
    /// Gets one creation for each member, in order: <see cref="JobCreationOutcome.Created"/> with the state it was stored
    /// in, or <see cref="JobCreationOutcome.Duplicate"/> with the id of the job that holds its key, which is no member.
    /// When nothing was stored, the creations end at the entry refused under DuplicatePolicy.Error, members first.
    /// </summary>
    public IReadOnlyList<JobCreation> Members { get; }

    /// <summary>Gets one creation for each batch continuation, in order, as <see cref="Members"/> has.</summary>
    public IReadOnlyList<JobCreation> Continuations { get; }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{nameof(BatchCreation)} {BatchId ?? "(nothing stored)"} {State} ({Members.Count} members, {Continuations.Count} continuations)";
}
