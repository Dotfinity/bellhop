using Microsoft.Extensions.Logging;

namespace Bellhop;

/// <summary>The node's own log events. The event ids are stable: operators filter and alert on them.</summary>
internal static partial class BellhopLog
{
    [LoggerMessage(EventId = 1000, EventName = "NodeStarting", Level = LogLevel.Debug,
        Message = "Bellhop node starting.")]
    public static partial void NodeStarting(ILogger logger);

    [LoggerMessage(EventId = 1001, EventName = "BuildToolingDetected", Level = LogLevel.Information,
        Message = "Bellhop is not starting the node: this process is the build-time tool {Tool}, which runs the application only to read its services.")]
    public static partial void BuildToolingDetected(ILogger logger, string tool);

    [LoggerMessage(EventId = 1002, EventName = "NodeStartFailed", Level = LogLevel.Error,
        Message = "The Bellhop node failed to start.")]
    public static partial void NodeStartFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1003, EventName = "NodeStopping", Level = LogLevel.Debug,
        Message = "Bellhop node stopping.")]
    public static partial void NodeStopping(ILogger logger);

    [LoggerMessage(EventId = 1010, EventName = "WorkerStarted", Level = LogLevel.Information,
        Message = "Bellhop worker started on queues {Queues} with concurrency {Concurrency}.")]
    public static partial void WorkerStarted(ILogger logger, string queues, string concurrency);

    [LoggerMessage(EventId = 1011, EventName = "WorkerStopped", Level = LogLevel.Information,
        Message = "Bellhop worker stopped.")]
    public static partial void WorkerStopped(ILogger logger);
}
