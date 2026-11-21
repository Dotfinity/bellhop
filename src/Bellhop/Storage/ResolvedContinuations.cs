using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// The continuations one store write resolved because a parent it moved succeeded, was dead-lettered, was cancelled or
/// was removed, and the batches it moved because a member finished or was removed, with the batch continuations those
/// moves resolved.
/// </summary>
/// <remarks>
/// A continuation is resolved in the same atomic step as its parent's outcome, and a batch is moved in the same atomic
/// step as its member's, so no reader ever sees the parent finished while a continuation it resolves still awaits, nor
/// every member finished while the batch is open. A cancellation goes down every awaiting continuation below the
/// cancelled job, and they are all listed here.
/// </remarks>
public sealed class ResolvedContinuations
{
    /// <summary>Creates the result.</summary>
    /// <param name="jobs">The continuations, each as the write left it; the list is kept as given.</param>
    /// <param name="batches">The batches the write moved, each as it left them; null for none. The list is kept as given.</param>
    /// <exception cref="ArgumentNullException"><paramref name="jobs"/> is null.</exception>
    public ResolvedContinuations(IReadOnlyList<JobInfo> jobs, IReadOnlyList<BatchInfo>? batches = null)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        Jobs = jobs;
        Batches = batches ?? [];
    }

    /// <summary>Gets a result that resolved no continuation and moved no batch.</summary>
    public static ResolvedContinuations None { get; } = new([]);

    /// <summary>
    /// Gets the continuations the write resolved, each as the write left it: <see cref="JobState.Enqueued"/> when its
    /// condition released it, <see cref="JobState.Cancelled"/> otherwise. A continuation comes after the job it continues
    /// when both are listed. A batch continuation, whose parent id is null and whose batch id names its batch, is listed
    /// when its batch's move released it or the batch's removal cancelled it. Empty when the write resolved none.
    /// </summary>
    public IReadOnlyList<JobInfo> Jobs { get; }

    /// <summary>
    /// Gets the batches the write moved, each as the write left it: <see cref="BatchState.Succeeded"/> or
    /// <see cref="BatchState.Completed"/>. Empty when the write moved none.
    /// </summary>
    public IReadOnlyList<BatchInfo> Batches { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(ResolvedContinuations)} ({Jobs.Count} jobs, {Batches.Count} batches)";
}
