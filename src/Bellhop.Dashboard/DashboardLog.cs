using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard;

/// <summary>The dashboard's log events. The event ids are stable: operators filter and alert on them.</summary>
internal static partial class DashboardLog
{
    [LoggerMessage(EventId = 3000, EventName = "DashboardOpenInDevelopment", Level = LogLevel.Information,
        Message = "The Bellhop dashboard at {Path} has no authorization requirement and the environment is Development, " +
            "so anonymous requests have operate permission, as the principal \"anonymous\", at a loopback host name and view " +
            "permission at any other. Outside Development the host " +
            "does not start like this: add RequireAuthorization or RequireBasicAuth, or call AllowAnonymous() to let anonymous " +
            "requests view it.")]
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
            "read, though never operate. Add RequireAuthorization, RequirePermissionPolicies, RequireRole, RequireClaim or " +
            "RequireBasicAuth to the dashboard to choose who can view and operate it.")]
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
        Message = "The Bellhop dashboard at {Path} could not write its answer to a request: the store returned a value this " +
            "dashboard does not know, such as a job state, transition reason or occurrence state from a newer version. The " +
            "request was answered 500. When it was an action, the action was made all the same, and DashboardActionPerformed logged it.")]
    public static partial void JobsWriteFailed(ILogger logger, string path, Exception exception);

    [LoggerMessage(EventId = 3012, EventName = "DashboardActionPerformed", Level = LogLevel.Information,
        Message = "{Principal} performed the Bellhop dashboard action {Action} on {Target}: {Result}.")]
    public static partial void ActionPerformed(ILogger logger, string principal, string action, string target, string result);

    [LoggerMessage(EventId = 3013, EventName = "DashboardActionRejected", Level = LogLevel.Information,
        Message = "The Bellhop dashboard action {Action} of {Principal} on {Target} was refused ({Rejection}); nothing was changed.")]
    public static partial void ActionRejected(ILogger logger, string principal, string action, string target, string rejection);

    [LoggerMessage(EventId = 3014, EventName = "DashboardActionFailed", Level = LogLevel.Warning,
        Message = "The Bellhop dashboard action {Action} of {Principal} on {Target} failed, so it may or may not have been " +
            "made; check its target before running it again.")]
    public static partial void ActionFailed(ILogger logger, string principal, string action, string target, Exception exception);

    [LoggerMessage(EventId = 3015, EventName = "DashboardNextRunsUnavailable", Level = LogLevel.Debug,
        Message = "The Bellhop dashboard at {Path} shows no next runs for the recurring job {RecurringJobName}: this node " +
            "cannot evaluate its stored schedule.")]
    public static partial void NextRunsUnavailable(ILogger logger, string path, string recurringJobName, Exception exception);

    [LoggerMessage(EventId = 3016, EventName = "DashboardNoOperateGrant", Level = LogLevel.Warning,
        Message = "No request can operate the Bellhop dashboard at {Path}: its RequireRole and RequireClaim calls grant only " +
            "view, and once they decide the levels its authorization requirement grants none of its own. Grant operate with " +
            "RequireRole or RequireClaim, or call ReadOnly() to say that nobody operates it.")]
    public static partial void NoOperateGrant(ILogger logger, string path);

    // The exception is null where it is the application's own for a job type with [Sensitive] members: its message could
    // quote one of their values. Its type is always given. Warning, then Debug for a while (JobLinkWarnings).
    [LoggerMessage(EventId = 3017, EventName = "DashboardJobLinkFailed",
        Message = "The Bellhop dashboard at {Path} shows no link on the page of a {JobName} job: its payload could not be " +
            "read, or the function given to AddJobLink threw, with {ExceptionType}.")]
    public static partial void JobLinkFailed(ILogger logger, LogLevel level, string path, string jobName, string exceptionType, Exception? exception);

    // Warning, then Debug for a while (JobLinkWarnings).
    [LoggerMessage(EventId = 3018, EventName = "DashboardJobLinkRefused",
        Message = "The Bellhop dashboard at {Path} shows no link on the page of a {JobName} job: the URL the function given " +
            "to AddJobLink computed {Reason}.")]
    public static partial void JobLinkRefused(ILogger logger, LogLevel level, string path, string jobName, string reason);

    [LoggerMessage(EventId = 3019, EventName = "DashboardLaunchSchemaUnavailable", Level = LogLevel.Debug,
        Message = "The Bellhop dashboard at {Path} has no launch form for the job type {JobName}: the serializer's metadata " +
            "does not describe its payload, so the launch page takes the payload as JSON text.")]
    public static partial void LaunchSchemaUnavailable(ILogger logger, string path, string jobName, Exception exception);

    [LoggerMessage(EventId = 3020, EventName = "DashboardLaunchNotRecorded", Level = LogLevel.Warning,
        Message = "{Principal} launched {Launched} from the Bellhop dashboard at {Path}, but the store could not record the " +
            "launch, so the recent launches list does not show it. The launch itself was made.")]
    public static partial void LaunchNotRecorded(ILogger logger, string path, string principal, string launched, Exception exception);

    // The application's code threw over a launch's payload, or while the job was created, and its message could quote
    // the payload, so only the exception's type is given here; DashboardLaunchPayloadFailedDetail gives the exception
    // itself at Debug.
    [LoggerMessage(EventId = 3021, EventName = "DashboardLaunchPayloadFailed", Level = LogLevel.Warning,
        Message = "The Bellhop dashboard at {Path} refused a launch of the job type {JobName} with 400: {Step} failed with " +
            "{ExceptionType}, so nothing was created. The exception is logged at Debug as DashboardLaunchPayloadFailedDetail, " +
            "since its message could quote the payload.")]
    public static partial void LaunchPayloadFailed(ILogger logger, string path, string jobName, string step, string exceptionType);

    [LoggerMessage(EventId = 3022, EventName = "DashboardLaunchPayloadFailedDetail", Level = LogLevel.Debug,
        Message = "The Bellhop dashboard at {Path} refused a launch of the job type {JobName}: {Step} failed. The exception's " +
            "message could quote the payload.")]
    public static partial void LaunchPayloadFailedDetail(ILogger logger, string path, string jobName, string step, Exception exception);

    [LoggerMessage(EventId = 3023, EventName = "DashboardBasicAuthLockedOut", Level = LogLevel.Warning,
        Message = "Basic authentication on the Bellhop dashboard at {Path} is locked for {Subject} until {LockedUntil}, after " +
            "{Failures} failed sign-ins within {Window}; every sign-in it covers is refused with 401 until then, even with " +
            "the right password. API keys are not affected.")]
    public static partial void BasicAuthLockedOut(ILogger logger, string path, string subject, DateTimeOffset lockedUntil, int failures, TimeSpan window);

    [LoggerMessage(EventId = 3024, EventName = "DashboardBasicAuthTrackingFull", Level = LogLevel.Warning,
        Message = "Basic authentication on the Bellhop dashboard at {Path} tracks failed sign-ins of at most {Capacity} " +
            "{Tracked}, and that many have failed within {Window}, so the failures of new ones are not counted until some " +
            "expire; the {Other} they come from are still counted.")]
    public static partial void BasicAuthTrackingFull(ILogger logger, string path, int capacity, string tracked, TimeSpan window, string other);

    [LoggerMessage(EventId = 3025, EventName = "DashboardNoBasicAuthOperator", Level = LogLevel.Warning,
        Message = "No user of the Bellhop dashboard at {Path} can operate it: every basic-authentication user has view " +
            "permission, the default. Give a user \"Permission\": \"Operate\", or call ReadOnly() to say that nobody operates it.")]
    public static partial void NoBasicAuthOperator(ILogger logger, string path);
}
