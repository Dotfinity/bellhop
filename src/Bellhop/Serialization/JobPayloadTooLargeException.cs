namespace Bellhop.Serialization;

/// <summary>
/// A job's serialized payload is larger than <see cref="BellhopOptions.PayloadHardLimit"/>, so the call that created it
/// stored nothing.
/// </summary>
public sealed class JobPayloadTooLargeException : Exception
{
    /// <summary>Creates the exception.</summary>
    public JobPayloadTooLargeException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The message.</param>
    public JobPayloadTooLargeException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public JobPayloadTooLargeException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    internal JobPayloadTooLargeException(string jobName, long size, long limit)
        : base(
            $"The payload of job \"{jobName}\" is {size} bytes, larger than the payload hard limit of {limit} bytes " +
            $"({BellhopOptions.SectionName}:{nameof(BellhopOptions.PayloadHardLimit)}), so nothing was stored. Keep large " +
            "data elsewhere and put a reference to it in the job.")
    {
        JobName = jobName;
        Size = size;
        Limit = limit;
    }

    /// <summary>Gets the stored name of the job, when known.</summary>
    public string? JobName { get; }

    /// <summary>Gets the payload's size, in UTF-8 bytes.</summary>
    public long Size { get; }

    /// <summary>Gets the hard limit it exceeded, in bytes.</summary>
    public long Limit { get; }
}
