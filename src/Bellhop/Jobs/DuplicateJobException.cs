namespace Bellhop.Jobs;

/// <summary>
/// A job was created with a unique key that an active job already holds, under <see cref="DuplicatePolicy.Error"/>,
/// so the call created nothing and left the existing job as it was.
/// </summary>
/// <remarks>
/// The message names the existing job's id but not the key, which can carry application data; read the key from
/// <see cref="UniqueKey"/>.
/// </remarks>
public sealed class DuplicateJobException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public DuplicateJobException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The message.</param>
    public DuplicateJobException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public DuplicateJobException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a refused call, as a test double of the client may.</summary>
    /// <param name="jobName">The stored name of the job the call would have created.</param>
    /// <param name="uniqueKey">The call's unique key.</param>
    /// <param name="existingJobId">The id of the active job that holds the key.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public DuplicateJobException(string jobName, string uniqueKey, JobId existingJobId)
        : base(CreateMessage(jobName, uniqueKey, existingJobId))
    {
        JobName = jobName;
        UniqueKey = uniqueKey;
        ExistingJobId = existingJobId;
    }

    /// <summary>Gets the stored name of the job the call would have created; null when the exception was created without one.</summary>
    public string? JobName { get; }

    /// <summary>Gets the call's unique key; null when the exception was created without one.</summary>
    public string? UniqueKey { get; }

    /// <summary>Gets the id of the active job that holds the key; null when the exception was created without one.</summary>
    public JobId? ExistingJobId { get; }

    private static string CreateMessage(string jobName, string uniqueKey, JobId existingJobId)
    {
        ArgumentNullException.ThrowIfNull(jobName);
        ArgumentNullException.ThrowIfNull(uniqueKey);
        ArgumentNullException.ThrowIfNull(existingJobId);
        return $"No job \"{jobName}\" was created: the active job {existingJobId} holds its unique key, and the duplicate " +
            $"policy is {nameof(DuplicatePolicy)}.{nameof(DuplicatePolicy.Error)}. The key is free again once that job has " +
            $"succeeded, been dead-lettered or been cancelled. Use {nameof(DuplicatePolicy)}.{nameof(DuplicatePolicy.Ignore)} " +
            "to get the existing job's id instead.";
    }
}
