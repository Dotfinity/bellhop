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
}
