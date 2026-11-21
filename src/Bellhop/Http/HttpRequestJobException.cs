namespace Bellhop.Http;

/// <summary>
/// An HTTP job's response did not satisfy the job: its status is not accepted, or its body does not satisfy the success
/// predicate. The attempt fails like any handler failure, so the retry policy decides what follows, and the response is
/// kept in the job's <see cref="HttpRequestJob.FailedResponseParameter"/> parameter.
/// </summary>
/// <remarks>The message gives the status and the reason, never the body or a header value.</remarks>
public sealed class HttpRequestJobException : Exception
{
    /// <summary>Creates the exception.</summary>
    public HttpRequestJobException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The message.</param>
    public HttpRequestJobException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public HttpRequestJobException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a response that did not satisfy the job.</summary>
    /// <param name="statusCode">The response's status code.</param>
    /// <param name="message">Why the response does not satisfy the job.</param>
    public HttpRequestJobException(int statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    /// <summary>Gets the response's status code; null when the exception was created without one.</summary>
    public int? StatusCode { get; }
}
