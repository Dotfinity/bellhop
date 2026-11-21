namespace Bellhop.Http;

/// <summary>
/// An outbound request was refused by Bellhop's rules before it was sent; when it was a redirect's, the requests before
/// it were sent. Its job cannot succeed however often it is tried, so, as a <see cref="PermanentJobFailureException"/>,
/// it is dead-lettered at once.
/// </summary>
/// <remarks>The message names the rule and the destination host only: never the URL's path or query, a header or the body.</remarks>
public sealed class OutboundRequestRefusedException : PermanentJobFailureException
{
    /// <summary>Creates the exception.</summary>
    public OutboundRequestRefusedException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The message.</param>
    public OutboundRequestRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public OutboundRequestRefusedException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a request the rule refused.</summary>
    /// <param name="rule">The rule that refused the request.</param>
    /// <param name="host">The destination's host, as Bellhop compares it with the allowlist; null when the request has none.</param>
    /// <param name="message">The message, which names the rule and the host.</param>
    public OutboundRequestRefusedException(OutboundRule rule, string? host, string message)
        : base(message)
    {
        Rule = rule;
        Host = host;
    }

    /// <summary>Gets the rule that refused the request; null when the exception was created without one.</summary>
    public OutboundRule? Rule { get; }

    /// <summary>
    /// Gets the destination's host, lower-case with an internationalized name in its ASCII (punycode) form; null when
    /// the exception was created without one or the request had no host.
    /// </summary>
    public string? Host { get; }
}
