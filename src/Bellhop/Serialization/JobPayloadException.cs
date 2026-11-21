namespace Bellhop.Serialization;

/// <summary>A job's payload, or its stored result, could not be written or read by the configured <see cref="IJobSerializer"/>.</summary>
/// <remarks>
/// The message names the job, its type and the types of the serializer's exceptions, and never includes payload
/// content. The serializer's exception is not attached, because its message can quote stored values.
/// </remarks>
public sealed class JobPayloadException : Exception
{
    /// <summary>Creates the exception.</summary>
    public JobPayloadException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The message.</param>
    public JobPayloadException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the serializer's exception.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The exception the serializer threw.</param>
    public JobPayloadException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    internal JobPayloadException(string jobName, string message)
        : base(message)
    {
        JobName = jobName;
    }

    /// <summary>Gets the stored name of the job whose payload failed, when known.</summary>
    public string? JobName { get; }
}
