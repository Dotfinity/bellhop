using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.DeleteJobAsync"/> did.</summary>
public sealed class JobDeletion
{
    /// <summary>Creates the result.</summary>
    /// <param name="job">The job as the call found it.</param>
    /// <param name="continuations">What the removal resolved; null for nothing.</param>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    public JobDeletion(JobInfo job, ResolvedContinuations? continuations = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        Job = job;
        Continuations = continuations ?? ResolvedContinuations.None;
    }

    /// <summary>
    /// Gets the job as the call found it; it was removed unless its state is <see cref="JobState.Processing"/>.
    /// </summary>
    public JobInfo Job { get; }

    /// <summary>
    /// Gets what the removal resolved in the same step: the job's awaiting continuations, cancelled with reason
    /// <see cref="JobTransitionReason.ParentRemoved"/>, with those below them; and, for a member, the batch it moved, with
    /// the batch continuations that move released. None for a job left processing.
    /// </summary>
    public ResolvedContinuations Continuations { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(JobDeletion)} {Job.Id} {Job.State} ({Continuations})";
}
