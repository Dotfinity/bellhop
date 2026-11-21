namespace Bellhop.Jobs;

/// <summary>
/// A call named a job id that no stored job has, because no job ever had it or because the job was deleted or removed
/// by retention.
/// </summary>
/// <remarks>
/// The base of every refusal for a job that does not exist, so one catch takes them all;
/// <see cref="ParentJobNotFoundException"/> is the one for a continuation's parent.
/// </remarks>
public class JobNotFoundException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public JobNotFoundException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The message.</param>
    public JobNotFoundException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public JobNotFoundException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a job id no stored job has, as a test double of the client may.</summary>
    /// <param name="jobId">The id the call named.</param>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    public JobNotFoundException(JobId jobId)
        : this(jobId, CreateMessage(jobId))
    {
    }

    /// <summary>Creates the exception for a job id no stored job has, with the message of a more specific refusal.</summary>
    /// <param name="jobId">The id the call named.</param>
    /// <param name="message">The message.</param>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    protected JobNotFoundException(JobId jobId, string message)
        : base(message)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        JobId = jobId;
    }

    /// <summary>Gets the id the call named; null when the exception was created without one.</summary>
    public JobId? JobId { get; }

    private static string CreateMessage(JobId jobId)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        return $"No job has id {jobId}. It never existed, or it was deleted or removed by retention.";
    }
}
