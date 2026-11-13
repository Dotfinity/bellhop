namespace Bellhop.Scheduling;

/// <summary>
/// <see cref="IRecurringJobManager"/> refused a call because of the stored recurring job, so the call changed nothing.
/// <see cref="Reason"/> says why, for a caller that answers each case differently, and the message says it for a person.
/// </summary>
public sealed class RecurringJobRejectedException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public RecurringJobRejectedException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The message.</param>
    public RecurringJobRejectedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public RecurringJobRejectedException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    internal RecurringJobRejectedException(string recurringJobName, RecurringJobRejection reason, RecurringJobOrigin? origin, string message)
        : base(message)
    {
        RecurringJobName = recurringJobName;
        Reason = reason;
        Origin = origin;
    }

    /// <summary>Gets the name of the recurring job the call named; null when the exception was created without one.</summary>
    public string? RecurringJobName { get; }

    /// <summary>Gets why the call was refused; <see cref="RecurringJobRejection.NameTaken"/> when the exception was created without a reason.</summary>
    public RecurringJobRejection Reason { get; }

    /// <summary>Gets the origin of the stored job the refusal is about; null when no such job was stored.</summary>
    public RecurringJobOrigin? Origin { get; }
}
