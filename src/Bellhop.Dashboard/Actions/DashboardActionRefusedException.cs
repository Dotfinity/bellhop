namespace Bellhop.Dashboard.Actions;

/// <summary>
/// The dashboard refused an operate action before it changed anything; the request is answered
/// <paramref name="statusCode"/> with the message, which the dashboard wrote and which never quotes the request.
/// </summary>
/// <param name="statusCode">The answer's status code.</param>
/// <param name="kind">Why, for the audit log, such as NotRunning or JobTypeNotRegistered.</param>
/// <param name="message">The answer's detail.</param>
internal sealed class DashboardActionRefusedException(int statusCode, string kind, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;

    public string Kind { get; } = kind;
}
