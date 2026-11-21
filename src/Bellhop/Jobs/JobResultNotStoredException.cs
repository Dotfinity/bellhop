namespace Bellhop.Jobs;

/// <summary>
/// A job succeeded but its result cannot be read, because none was stored: it was larger than
/// <see cref="BellhopOptions.ResultSizeLimit"/> and was dropped, or the job stored none.
/// </summary>
/// <remarks>
/// <see cref="Size"/> and <see cref="Limit"/> are set only for a result dropped for its size. A job stores none when its
/// type returns none, when its result could not be serialized, or when it succeeded before results were stored.
/// </remarks>
public sealed class JobResultNotStoredException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public JobResultNotStoredException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The message.</param>
    public JobResultNotStoredException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public JobResultNotStoredException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a succeeded job that stored no result, as a test double of the client may.</summary>
    /// <param name="jobId">The job's id.</param>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    public JobResultNotStoredException(JobId jobId)
        : base(NoneMessage(jobId))
    {
        JobId = jobId;
    }

    /// <summary>Creates the exception for a succeeded job whose result was dropped for its size.</summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="size">The dropped result's size in UTF-8 bytes.</param>
    /// <param name="limit">The <see cref="BellhopOptions.ResultSizeLimit"/> of the node that read it, in bytes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    public JobResultNotStoredException(JobId jobId, long size, long limit)
        : base(DroppedMessage(jobId, size, limit))
    {
        JobId = jobId;
        Size = size;
        Limit = limit;
    }

    /// <summary>Gets the job's id; null when the exception was created without one.</summary>
    public JobId? JobId { get; }

    /// <summary>Gets the dropped result's size in UTF-8 bytes; null when no result was dropped for its size.</summary>
    public long? Size { get; }

    /// <summary>Gets the reading node's result size limit in bytes; null when no result was dropped for its size.</summary>
    public long? Limit { get; }

    private static string NoneMessage(JobId jobId)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        return $"Job {jobId} succeeded but stored no result: its type returns none, its result could not be serialized, or " +
            "it succeeded before results were stored.";
    }

    private static string DroppedMessage(JobId jobId, long size, long limit)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        return $"Job {jobId} succeeded, but its result of {size} bytes was larger than {BellhopOptions.SectionName}:" +
            $"{nameof(BellhopOptions.ResultSizeLimit)} ({limit} bytes on this node), so it was not stored.";
    }
}
