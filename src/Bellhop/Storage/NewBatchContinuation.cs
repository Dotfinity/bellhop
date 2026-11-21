using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>A batch continuation to store with its batch (<see cref="IJobStore.CreateBatchAsync"/>).</summary>
public sealed class NewBatchContinuation
{
    /// <summary>Creates the continuation.</summary>
    /// <param name="job">The job; it has no time, no delay and no parent id.</param>
    /// <param name="condition">
    /// Which outcome of the batch releases it; the store refuses any condition but
    /// <see cref="ContinuationCondition.OnBatchSucceeded"/> and <see cref="ContinuationCondition.OnBatchCompleted"/>.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    public NewBatchContinuation(NewJob job, ContinuationCondition condition)
    {
        ArgumentNullException.ThrowIfNull(job);
        Job = job;
        Condition = condition;
    }

    /// <summary>Gets the job.</summary>
    public NewJob Job { get; }

    /// <summary>Gets which outcome of the batch releases the job.</summary>
    public ContinuationCondition Condition { get; }
}
