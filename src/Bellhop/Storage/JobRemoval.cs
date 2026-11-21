using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.RemoveExpiredJobsAsync"/> removed.</summary>
public sealed class JobRemoval
{
    /// <summary>Creates the result.</summary>
    /// <param name="jobs">The jobs removed, each as the call found it; the list is kept as given.</param>
    /// <param name="continuations">The continuations the removal cancelled; null for none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="jobs"/> is null.</exception>
    public JobRemoval(IReadOnlyList<JobInfo> jobs, ResolvedContinuations? continuations = null)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        Jobs = jobs;
        Continuations = continuations ?? ResolvedContinuations.None;
    }

    /// <summary>Gets a result that removed nothing.</summary>
    public static JobRemoval None { get; } = new([]);

    /// <summary>Gets the jobs the call removed, each as it found them.</summary>
    public IReadOnlyList<JobInfo> Jobs { get; }

    /// <summary>
    /// Gets the awaiting continuations of the removed jobs, cancelled in the same step with reason
    /// <see cref="JobTransitionReason.ParentRemoved"/>, and those below them, cancelled with reason
    /// <see cref="JobTransitionReason.ParentCancelled"/>.
    /// </summary>
    public ResolvedContinuations Continuations { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(JobRemoval)} ({Jobs.Count} jobs, {Continuations})";
}
