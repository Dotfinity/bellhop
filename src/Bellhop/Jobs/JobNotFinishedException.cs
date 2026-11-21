namespace Bellhop.Jobs;

/// <summary>
/// A call needed a job to have succeeded, such as to read its result, but the job was read in another state: not
/// finished yet, or finished without succeeding.
/// </summary>
public sealed class JobNotFinishedException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public JobNotFinishedException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The message.</param>
    public JobNotFinishedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public JobNotFinishedException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a job that has no result to read yet, as a test double of the client may.</summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="state">The state the job was read in.</param>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    public JobNotFinishedException(JobId jobId, JobState state)
        : base(CreateMessage(jobId, state))
    {
        JobId = jobId;
        State = state;
    }

    /// <summary>Gets the job's id; null when the exception was created without one.</summary>
    public JobId? JobId { get; }

    /// <summary>Gets the state the job was read in; null when the exception was created without one.</summary>
    public JobState? State { get; }

    private static string CreateMessage(JobId jobId, JobState state)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        return $"Job {jobId} is {state}, so it has no result to read: a result is stored when the job succeeds. Wait for " +
            $"that with {nameof(IJobClient)}.{nameof(IJobClient.WaitForCompletionAsync)}.";
    }
}
