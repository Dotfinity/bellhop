using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.CancelJobAsync"/> did to a job.</summary>
public sealed class JobCancellation
{
    /// <summary>Creates the result.</summary>
    /// <param name="job">The job as the call left it.</param>
    /// <param name="previousState">The job's state when the call found it.</param>
    /// <param name="changed">Whether the call cancelled the job or recorded its cancellation request.</param>
    /// <param name="continuations">
    /// The awaiting continuations the call cancelled with the job; null for none.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    public JobCancellation(JobInfo job, JobState previousState, bool changed, ResolvedContinuations? continuations = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        Job = job;
        PreviousState = previousState;
        Changed = changed;
        Continuations = continuations ?? ResolvedContinuations.None;
    }

    /// <summary>
    /// Gets the job as the call left it: <see cref="JobState.Cancelled"/>; <see cref="JobState.Processing"/> with
    /// <see cref="JobInfo.CancellationRequested"/> set; or finished, as it was.
    /// </summary>
    public JobInfo Job { get; }

    /// <summary>Gets the job's state when the call found it.</summary>
    public JobState PreviousState { get; }

    /// <summary>
    /// Gets whether this call cancelled the job or recorded its cancellation request; false when an earlier call had
    /// done so, or the job had already finished.
    /// </summary>
    public bool Changed { get; }

    /// <summary>
    /// Gets the awaiting continuations below the job that the call cancelled with it, with reason
    /// <see cref="JobTransitionReason.ParentCancelled"/>; none unless the call cancelled the job.
    /// </summary>
    public ResolvedContinuations Continuations { get; }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{nameof(JobCancellation)} {Job.Id} {PreviousState} -> {Job.State}{(Changed ? string.Empty : " (unchanged)")}";
}
