using Microsoft.Extensions.Logging;

namespace Bellhop;

/// <summary>
/// Bellhop's log events: the node's in the 1000s, jobs' in the 2000s. The event ids are stable: operators filter and
/// alert on them.
/// </summary>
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

    [LoggerMessage(EventId = 2000, EventName = "PayloadAboveSoftLimit", Level = LogLevel.Warning,
        Message = "The payload of job {JobId} (\"{JobName}\") is {Size} bytes, larger than the payload soft limit of {Limit} bytes. " +
            "The job was stored; large payloads slow the store down, so keep large data elsewhere and put a reference to it in the job.")]
    public static partial void PayloadAboveSoftLimit(ILogger logger, JobId jobId, string jobName, long size, long limit);

    [LoggerMessage(EventId = 2001, EventName = "JobCreationFailed", Level = LogLevel.Error,
        Message = "Bellhop could not create a job \"{JobName}\" in queue \"{Queue}\". The failure is thrown to the caller. " +
            "When the store failed or did not answer, the job may still have been stored, and calling again can create a second one.")]
    public static partial void JobCreationFailed(ILogger logger, string jobName, string queue, Exception exception);

    [LoggerMessage(EventId = 2002, EventName = "JobReadFailed", Level = LogLevel.Error,
        Message = "Bellhop could not read job {JobId} from the store. The failure is thrown to the caller.")]
    public static partial void JobReadFailed(ILogger logger, JobId jobId, Exception exception);

    [LoggerMessage(EventId = 2010, EventName = "JobsPromoted", Level = LogLevel.Debug,
        Message = "Bellhop moved {Count} due jobs to enqueued.")]
    public static partial void JobsPromoted(ILogger logger, int count);

    [LoggerMessage(EventId = 2011, EventName = "PromotionFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not move due jobs to enqueued (failed passes in a row: {FailedPasses}); it tries again " +
            "every {Interval}. Due jobs wait until a promotion succeeds. While the failures last, they are logged at Debug as " +
            "PromotionStillFailing, and here again once a minute.")]
    public static partial void PromotionFailed(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2012, EventName = "PromotionStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not move due jobs to enqueued (failed passes in a row: {FailedPasses}); it tries again in {Interval}.")]
    public static partial void PromotionStillFailing(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2013, EventName = "PromotionRecovered", Level = LogLevel.Information,
        Message = "Bellhop moves due jobs to enqueued again, after {FailedPasses} failed passes in a row.")]
    public static partial void PromotionRecovered(ILogger logger, int failedPasses);
}
