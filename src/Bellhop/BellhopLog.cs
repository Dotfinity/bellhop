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

    [LoggerMessage(EventId = 1004, EventName = "NodeRunning", Level = LogLevel.Information,
        Message = "Bellhop node running.\n" +
            "  Store: {Store}, schema version {SchemaVersion} (expected {ExpectedSchemaVersion})\n" +
            "  Registered: {Registered}\n" +
            "  Worker: {Worker}\n" +
            "  Jobs: {JobCount} registered\n" +
            "  Recurring: {Recurring}\n" +
            "  Dashboard: {Dashboard}")]
    public static partial void NodeRunning(
        ILogger logger,
        string store,
        int schemaVersion,
        int expectedSchemaVersion,
        string registered,
        string worker,
        int jobCount,
        string recurring,
        string dashboard);

    [LoggerMessage(EventId = 1005, EventName = "InMemoryStoreInUse", Level = LogLevel.Warning,
        Message = "Bellhop is using the in-memory store, because no store is configured, in the {Environment} environment. " +
            "Its jobs are lost when the process stops and no other process sees them. Configure a store for anything but development.")]
    public static partial void InMemoryStoreInUse(ILogger logger, string environment);

    [LoggerMessage(EventId = 1006, EventName = "RecurringJobsWithoutWorker", Level = LogLevel.Warning,
        Message = "This node declares {Count} recurring jobs ({RecurringJobs}) but has no worker, so it will not create, " +
            "update or keep those recurring jobs alive. Declare them on the worker nodes, or call AddWorker on this node.")]
    public static partial void RecurringJobsWithoutWorker(ILogger logger, int count, string recurringJobs);

    [LoggerMessage(EventId = 1007, EventName = "NothingRegistered", Level = LogLevel.Warning,
        Message = "Bellhop will do nothing on this node: none of the client, the worker and the alerts is registered, and " +
            "the dashboard is not mapped. Call AddClient or AddWorker in AddBellhop, or remove AddBellhop.")]
    public static partial void NothingRegistered(ILogger logger);

    [LoggerMessage(EventId = 1008, EventName = "SchemaMigrated", Level = LogLevel.Information,
        Message = "Bellhop migrated the store's schema from version {FromVersion} to version {ToVersion}: {Migrations}.")]
    public static partial void SchemaMigrated(ILogger logger, int fromVersion, int toVersion, string migrations);

    [LoggerMessage(EventId = 1010, EventName = "WorkerStarted", Level = LogLevel.Information,
        Message = "Bellhop worker started on queues {Queues} with concurrency {Concurrency}.")]
    public static partial void WorkerStarted(ILogger logger, string queues, string concurrency);

    [LoggerMessage(EventId = 1011, EventName = "WorkerStopped", Level = LogLevel.Information,
        Message = "Bellhop worker stopped.")]
    public static partial void WorkerStopped(ILogger logger);
}
