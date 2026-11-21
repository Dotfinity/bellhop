namespace Bellhop.Jobs;

/// <summary>
/// A job that continues a whole batch (<see cref="IJobClient.CreateBatchAsync"/>): it awaits the batch's outcome rather
/// than one job's, and its condition says which outcome releases it.
/// </summary>
public sealed class BatchContinuation
{
    /// <summary>Creates the continuation.</summary>
    /// <param name="job">
    /// The job. Its runtime type must be registered, or derive from a registered type that declares it with
    /// [JsonDerivedType], as for <see cref="IJobClient.EnqueueAsync{TJob}"/>.
    /// </param>
    /// <param name="condition">
    /// Which outcome of the batch releases it: <see cref="ContinuationCondition.OnBatchSucceeded"/> or
    /// <see cref="ContinuationCondition.OnBatchCompleted"/>; <see cref="IJobClient.CreateBatchAsync"/> refuses any other.
    /// </param>
    /// <param name="options">Settings for this continuation's job, or null for the job type's.</param>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    public BatchContinuation(object job, ContinuationCondition condition, EnqueueOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        Job = job;
        Condition = condition;
        Options = options;
    }

    /// <summary>Gets the job.</summary>
    public object Job { get; }

    /// <summary>Gets which outcome of the batch releases the job.</summary>
    public ContinuationCondition Condition { get; }

    /// <summary>Gets the settings for this continuation's job; null for the job type's.</summary>
    public EnqueueOptions? Options { get; }
}
