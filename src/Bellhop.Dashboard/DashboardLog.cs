using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard;

/// <summary>The dashboard's log events. The event ids are stable: operators filter and alert on them.</summary>
internal static partial class DashboardLog
{
    [LoggerMessage(EventId = 3000, EventName = "DashboardOpenInDevelopment", Level = LogLevel.Information,
        Message = "The Bellhop dashboard at {Path} has no authorization requirement and the environment is Development, " +
            "so anonymous requests have operate permission, as the principal \"anonymous\". Outside Development the host " +
            "does not start like this: add RequireAuthorization, or call AllowAnonymous() to let anonymous requests view it.")]
    public static partial void OpenInDevelopment(ILogger logger, string path);

    [LoggerMessage(EventId = 3001, EventName = "DashboardOpenToAnonymousViewers", Level = LogLevel.Warning,
        Message = "The Bellhop dashboard at {Path} is open to anonymous viewers: AllowAnonymous() was called, so anonymous " +
            "requests can view every page and JSON API read, though never operate. {Operators}")]
    public static partial void OpenToAnonymousViewers(ILogger logger, string path, string operators);

    [LoggerMessage(EventId = 3002, EventName = "DashboardNotOpen", Level = LogLevel.Warning,
        Message = "The Bellhop dashboard at {Path} answered {Method} {RequestPath} with 503: the Bellhop node has not " +
            "finished starting, so the dashboard's access rules are not decided yet.")]
    public static partial void NotOpen(ILogger logger, string path, string method, string requestPath);

    [LoggerMessage(EventId = 3003, EventName = "DashboardRequestRefused", Level = LogLevel.Debug,
        Message = "The Bellhop dashboard refused {Method} {RequestPath} with {StatusCode}: {Reason}")]
    public static partial void RequestRefused(ILogger logger, string method, string requestPath, int statusCode, string reason);

    [LoggerMessage(EventId = 3004, EventName = "DashboardProtectedOnlyByFallbackPolicy", Level = LogLevel.Warning,
        Message = "The Bellhop dashboard at {Path} has no authorization requirement of its own and is protected only by the " +
            "host's fallback authorization policy, so every request that passes that policy can view every page and JSON API " +
            "read, though never operate. Add RequireAuthorization or RequirePermissionPolicies to the dashboard to choose who " +
            "can view and operate it.")]
    public static partial void ProtectedOnlyByFallbackPolicy(ILogger logger, string path);

    [LoggerMessage(EventId = 3005, EventName = "DashboardOverviewReadFailed", Level = LogLevel.Warning,
        Message = "The Bellhop dashboard at {Path} could not read the overview from the store (failed reads in a row: " +
            "{FailedReads}); open pages keep what they showed and the next update tries again. While the failures last, " +
            "they are logged at Debug as DashboardOverviewReadStillFailing, and here again once a minute.")]
    public static partial void OverviewReadFailed(ILogger logger, string path, int failedReads, Exception exception);

    [LoggerMessage(EventId = 3006, EventName = "DashboardOverviewReadStillFailing", Level = LogLevel.Debug,
        Message = "The Bellhop dashboard at {Path} still could not read the overview from the store (failed reads in a row: {FailedReads}).")]
    public static partial void OverviewReadStillFailing(ILogger logger, string path, int failedReads, Exception exception);

    [LoggerMessage(EventId = 3007, EventName = "DashboardOverviewReadRecovered", Level = LogLevel.Information,
        Message = "The Bellhop dashboard at {Path} reads the overview from the store again, after {FailedReads} failed reads in a row.")]
    public static partial void OverviewReadRecovered(ILogger logger, string path, int failedReads);

    [LoggerMessage(EventId = 3008, EventName = "DashboardJobsReadFailed", Level = LogLevel.Warning,
        Message = "The Bellhop dashboard at {Path} could not read jobs from the store (failed reads in a row: {FailedReads}); " +
            "the request was answered 503 and the next request tries again. While the failures last, they are logged at " +
            "Debug as DashboardJobsReadStillFailing, and here again once a minute.")]
    public static partial void JobsReadFailed(ILogger logger, string path, int failedReads, Exception exception);

    [LoggerMessage(EventId = 3009, EventName = "DashboardJobsReadStillFailing", Level = LogLevel.Debug,
        Message = "The Bellhop dashboard at {Path} still could not read jobs from the store (failed reads in a row: {FailedReads}).")]
    public static partial void JobsReadStillFailing(ILogger logger, string path, int failedReads, Exception exception);

    [LoggerMessage(EventId = 3010, EventName = "DashboardJobsReadRecovered", Level = LogLevel.Information,
        Message = "The Bellhop dashboard at {Path} reads jobs from the store again, after {FailedReads} failed reads in a row.")]
    public static partial void JobsReadRecovered(ILogger logger, string path, int failedReads);

    [LoggerMessage(EventId = 3011, EventName = "DashboardJobsWriteFailed", Level = LogLevel.Error,
        Message = "The Bellhop dashboard at {Path} could not write a job read's response: the store returned a value this " +
            "dashboard does not know, such as a job state or transition reason from a newer version. The request was " +
            "answered 500.")]
    public static partial void JobsWriteFailed(ILogger logger, string path, Exception exception);
}
