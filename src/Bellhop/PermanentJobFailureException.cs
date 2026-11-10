using Bellhop.Execution;

namespace Bellhop;

/// <summary>
/// Thrown by a handler or execution middleware to say that its job cannot succeed however often it is tried: the job
/// is dead-lettered at once, without asking the <see cref="IRetryPolicy"/> and whatever attempts it has left.
/// </summary>
/// <remarks>
/// Only this exception and types derived from it count, not one that holds it as an inner exception. Like any failed
/// attempt, its type, message and stack trace are stored with the job.
/// </remarks>
public class PermanentJobFailureException : Exception
{
    /// <summary>Creates the exception.</summary>
    public PermanentJobFailureException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">Why the job cannot succeed.</param>
    public PermanentJobFailureException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    /// <param name="message">Why the job cannot succeed.</param>
    /// <param name="innerException">The exception that caused it.</param>
    public PermanentJobFailureException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
