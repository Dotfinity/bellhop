using System.Collections;
using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// What <see cref="IJobStore.RecoverExpiredLeasesAsync"/> did: the jobs it took back, as a list, and the continuations
/// their outcomes resolved.
/// </summary>
public sealed class LeaseRecovery : IReadOnlyList<JobInfo>
{
    private readonly IReadOnlyList<JobInfo> _jobs;

    /// <summary>Creates the result.</summary>
    /// <param name="jobs">The jobs the call took back, each as the call left it; the list is kept as given.</param>
    /// <param name="continuations">The continuations their outcomes resolved.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public LeaseRecovery(IReadOnlyList<JobInfo> jobs, ResolvedContinuations continuations)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(continuations);
        _jobs = jobs;
        Continuations = continuations;
    }

    /// <summary>Gets a result that took back no job.</summary>
    public static LeaseRecovery None { get; } = new([], ResolvedContinuations.None);

    /// <summary>
    /// Gets the continuations resolved by the jobs this call dead-lettered or cancelled; none for a job it put back to
    /// <see cref="JobState.Enqueued"/>.
    /// </summary>
    public ResolvedContinuations Continuations { get; }

    /// <summary>Gets how many jobs the call took back.</summary>
    public int Count => _jobs.Count;

    /// <summary>Gets a job the call took back, as the call left it.</summary>
    /// <param name="index">The job's place, in the order the call moved them.</param>
    public JobInfo this[int index] => _jobs[index];

    /// <inheritdoc/>
    public IEnumerator<JobInfo> GetEnumerator() => _jobs.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(LeaseRecovery)} ({Count} jobs, {Continuations.Jobs.Count} continuations)";
}
