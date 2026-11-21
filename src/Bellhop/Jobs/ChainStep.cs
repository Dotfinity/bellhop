namespace Bellhop.Jobs;

/// <summary>One job of a chain (<see cref="IJobClient.ChainAsync"/>), with its own settings.</summary>
public sealed class ChainStep
{
    /// <summary>Creates the step.</summary>
    /// <param name="job">
    /// The job. Its runtime type must be registered, or derive from a registered type that declares it with
    /// [JsonDerivedType], as for <see cref="IJobClient.EnqueueAsync{TJob}"/>.
    /// </param>
    /// <param name="options">Settings for this step's job, or null for the job type's.</param>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    public ChainStep(object job, EnqueueOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        Job = job;
        Options = options;
    }

    /// <summary>Gets the job.</summary>
    public object Job { get; }

    /// <summary>Gets the settings for this step's job; null for the job type's.</summary>
    public EnqueueOptions? Options { get; }
}
