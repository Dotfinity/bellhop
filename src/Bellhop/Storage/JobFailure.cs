using System.Text;
using Bellhop.Serialization;

namespace Bellhop.Storage;

/// <summary>
/// The exception a failed attempt ended with, as a job's history stores it on the transition that ended the attempt;
/// that transition's node is the node that ran the attempt.
/// </summary>
/// <remarks>
/// Bellhop shortens each text to its limit and replaces any character no store can keep, so a failure is always
/// stored. The texts are the application's exception's own and can hold anything it put there.
/// </remarks>
public sealed class JobFailure
{
    /// <summary>The longest exception type, in UTF-16 characters, that every store must keep.</summary>
    public const int MaxExceptionTypeLength = 1_000;

    /// <summary>The longest message, in UTF-16 characters, that every store must keep.</summary>
    public const int MaxMessageLength = 4_000;

    /// <summary>The longest stack trace, in UTF-16 characters, that every store must keep.</summary>
    public const int MaxStackTraceLength = 32_000;

    private const string _truncated = " [truncated]";

    /// <summary>Creates the failure.</summary>
    /// <param name="exceptionType">The exception's type, by its full name; not empty or white space.</param>
    /// <param name="message">The exception's message; may be empty.</param>
    /// <param name="stackTrace">The exception's stack trace; may be empty.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">
    /// A text is longer than its limit or holds a NUL character or an unpaired surrogate, or the type is blank.
    /// </exception>
    public JobFailure(string exceptionType, string message, string stackTrace)
    {
        StoreText.Validate(exceptionType, MaxExceptionTypeLength, allowBlank: false, nameof(exceptionType));
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(stackTrace);
        if (message.Length > 0)
        {
            StoreText.Validate(message, MaxMessageLength, allowBlank: true, nameof(message));
        }

        if (stackTrace.Length > 0)
        {
            StoreText.Validate(stackTrace, MaxStackTraceLength, allowBlank: true, nameof(stackTrace));
        }

        ExceptionType = exceptionType;
        Message = message;
        StackTrace = stackTrace;
    }

    /// <summary>Gets the exception's type, by its full name, such as <c>System.InvalidOperationException</c>.</summary>
    public string ExceptionType { get; }

    /// <summary>Gets the exception's message; empty when it had none.</summary>
    public string Message { get; }

    /// <summary>
    /// Gets the exception as <see cref="Exception.ToString()"/> writes it: its type, message and stack trace, followed
    /// by those of its inner exceptions, which usually say where the failure began.
    /// </summary>
    public string StackTrace { get; }

    /// <summary>
    /// The failure of an exception, never throwing: a member of the exception that throws when read is replaced by a
    /// note saying so. The message and the text are masked by <paramref name="masker"/> before they are shortened, so a
    /// sensitive value cut at the limit cannot leave its first part.
    /// </summary>
    internal static JobFailure From(Exception exception, SensitiveValueMasker? masker = null)
    {
        var type = exception.GetType();
        return new JobFailure(
            Fit(type.FullName ?? type.Name, MaxExceptionTypeLength),
            Fit(Masked(masker, Read(() => exception.Message, "message")), MaxMessageLength),
            Fit(Masked(masker, Read(exception.ToString, "text")), MaxStackTraceLength));
    }

    private static string Masked(SensitiveValueMasker? masker, string text) => masker is null ? text : masker.Mask(text);

    private static string Read(Func<string?> read, string what)
    {
        try
        {
            return read() ?? string.Empty;
        }
        catch (Exception exception)
        {
            return $"(The exception's {what} could not be read: {exception.GetType().FullName}.)";
        }
    }

    /// <summary>Replaces what no store can keep with U+FFFD and shortens the text to the limit, without splitting a pair.</summary>
    private static string Fit(string text, int maxLength)
    {
        var fitted = new StringBuilder(Math.Min(text.Length, maxLength));
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                fitted.Append(c).Append(text[++i]);
            }
            else
            {
                fitted.Append(c == '\0' || char.IsSurrogate(c) ? '\uFFFD' : c);
            }
        }

        if (fitted.Length <= maxLength)
        {
            return fitted.ToString();
        }

        var keep = maxLength - _truncated.Length;
        if (char.IsHighSurrogate(fitted[keep - 1]))
        {
            keep--;
        }

        return fitted.ToString(0, keep) + _truncated;
    }
}
