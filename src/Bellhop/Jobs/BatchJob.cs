namespace Bellhop.Jobs;

/// <summary>One member job of a batch (<see cref="IJobClient.CreateBatchAsync"/>), with its own settings.</summary>
public sealed class BatchJob
{
    /// <summary>Creates the member.</summary>
    /// <param name="job">
    /// The job. Its runtime type must be registered, or derive from a registered type that declares it with
    /// [JsonDerivedType], as for <see cref="IJobClient.EnqueueAsync{TJob}"/>.
    /// </param>
    /// <param name="options">Settings for this member's job, or null for the job type's.</param>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    public BatchJob(object job, EnqueueOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        Job = job;
        Options = options;
    }

    /// <summary>Gets the job.</summary>
    public object Job { get; }

    /// <summary>Gets the settings for this member's job; null for the job type's.</summary>
    public EnqueueOptions? Options { get; }
}
