using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.EndRunAsync"/> did to a job whose run it ended.</summary>
public sealed class RunEnded
{
    /// <summary>Creates the answer.</summary>
    /// <param name="state">The state the job was left in.</param>
    /// <param name="continuations">What the job's end resolved.</param>
    /// <exception cref="ArgumentNullException"><paramref name="continuations"/> is null.</exception>
    public RunEnded(JobState state, ResolvedContinuations continuations)
    {
        ArgumentNullException.ThrowIfNull(continuations);
        State = state;
        Continuations = continuations;
    }

    /// <summary>
    /// Gets the state the job was left in: the outcome's, or Cancelled when a requested cancellation took precedence over it.
    /// </summary>
    public JobState State { get; }

    /// <summary>Gets the continuations and batches the job's end resolved; none for a retry or a run handed back.</summary>
    public ResolvedContinuations Continuations { get; }

    /// <summary>Returns the state and how many continuations were resolved.</summary>
    /// <returns>The answer's description.</returns>
    public override string ToString() => $"{nameof(RunEnded)} {State} ({Continuations.Jobs.Count} continuations)";
}
