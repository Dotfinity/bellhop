using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>One batch that <see cref="IJobStore.RemoveExpiredBatchesAsync"/> removed, with the members it took with it.</summary>
public sealed class BatchRemoval
{
    /// <summary>Creates the result.</summary>
    /// <param name="batch">The batch as the call found it.</param>
    /// <param name="members">The members removed with it, each as the call found them; the list is kept as given.</param>
    /// <param name="continuations">The continuations the removal cancelled; null for none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="batch"/> or <paramref name="members"/> is null.</exception>
    public BatchRemoval(BatchInfo batch, IReadOnlyList<JobInfo> members, ResolvedContinuations? continuations = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(members);
        Batch = batch;
        Members = members;
        Continuations = continuations ?? ResolvedContinuations.None;
    }

    /// <summary>Gets the batch as the call found it: <see cref="BatchState.Completed"/> or <see cref="BatchState.Succeeded"/>.</summary>
    public BatchInfo Batch { get; }

    /// <summary>
    /// Gets the members removed with the batch, each as the call found it; a member deleted or removed before is not
    /// among them.
    /// </summary>
    public IReadOnlyList<JobInfo> Members { get; }

    /// <summary>
    /// Gets the continuations cancelled in the same step: the awaiting continuations of the removed members, with reason
    /// <see cref="JobTransitionReason.ParentRemoved"/>, the batch's awaiting batch continuations, with reason
    /// <see cref="JobTransitionReason.BatchRemoved"/>, and those below either, with reason
    /// <see cref="JobTransitionReason.ParentCancelled"/>.
    /// </summary>
    public ResolvedContinuations Continuations { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(BatchRemoval)} {Batch.Id} ({Members.Count} members, {Continuations})";
}
