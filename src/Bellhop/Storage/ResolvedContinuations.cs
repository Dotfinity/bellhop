using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// The continuations one store write resolved because a parent it moved succeeded, was dead-lettered or was cancelled.
/// </summary>
/// <remarks>
/// A continuation is resolved in the same atomic step as its parent's outcome, so no reader ever sees the parent
/// finished while a continuation it resolves still awaits. A cancellation goes down every awaiting continuation below the
/// cancelled job, and they are all listed here.
/// </remarks>
public sealed class ResolvedContinuations
{
    /// <summary>Creates the result.</summary>
    /// <param name="jobs">The continuations, each as the write left it; the list is kept as given.</param>
    /// <exception cref="ArgumentNullException"><paramref name="jobs"/> is null.</exception>
    public ResolvedContinuations(IReadOnlyList<JobInfo> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        Jobs = jobs;
    }

    /// <summary>Gets a result that resolved no continuation.</summary>
    public static ResolvedContinuations None { get; } = new([]);

    /// <summary>
    /// Gets the continuations the write resolved, each as the write left it: <see cref="JobState.Enqueued"/> when its
    /// condition released it, <see cref="JobState.Cancelled"/> otherwise. A continuation comes after the job it continues
    /// when both are listed. Empty when the write resolved none.
    /// </summary>
    public IReadOnlyList<JobInfo> Jobs { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(ResolvedContinuations)} ({Jobs.Count})";
}
