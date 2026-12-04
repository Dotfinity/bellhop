using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Bellhop.Logging;

/// <summary>
/// Bellhop's log events: the node's in the 1000s (notifications' from 1035, their sending from 1065), jobs' in the 2000s (recurring jobs' from 2100, throttles' from 2210, outbound calls' from 2240). The event ids are
/// stable: operators filter and alert on them.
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
            "  Store: {Store}, namespace {Namespace}, schema version {SchemaVersion} (expected {ExpectedSchemaVersion})\n" +
            "  Registered: {Registered}\n" +
            "  Worker: {Worker}\n" +
            "  Jobs: {JobCount} registered\n" +
            "  Recurring: {Recurring}\n" +
            "  Dashboard: {Dashboard}")]
    public static partial void NodeRunning(
        ILogger logger,
        string store,
        string @namespace,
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
            "the dashboard is not mapped. Call AddClient, AddWorker or AddAlerts in AddBellhop, or remove AddBellhop.")]
    public static partial void NothingRegistered(ILogger logger);

    [LoggerMessage(EventId = 1008, EventName = "SchemaMigrated", Level = LogLevel.Information,
        Message = "Bellhop migrated the store's schema from version {FromVersion} to version {ToVersion}: {Migrations}.")]
    public static partial void SchemaMigrated(ILogger logger, int fromVersion, int toVersion, string migrations);

    [LoggerMessage(EventId = 1009, EventName = "StoppingApplication", Level = LogLevel.Critical,
        Message = "Bellhop is stopping the application: the node failed to start after the host's start had completed, " +
            "because the store could not be reached at first. A failed start fails the host's start; the NodeStartFailed " +
            "entry before this one gives the reason.")]
    public static partial void StoppingApplication(ILogger logger);

    [LoggerMessage(EventId = 1010, EventName = "WorkerStarted", Level = LogLevel.Information,
        Message = "Bellhop worker started on queues {Queues} with concurrency {Concurrency}.")]
    public static partial void WorkerStarted(ILogger logger, string queues, string concurrency);

    [LoggerMessage(EventId = 1011, EventName = "WorkerStopped", Level = LogLevel.Information,
        Message = "Bellhop worker stopped.")]
    public static partial void WorkerStopped(ILogger logger);

    [LoggerMessage(EventId = 1012, EventName = "NodeHeartbeatFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not record this node's heartbeat (failed in a row: {FailedPasses}); it tries again every " +
            "{Interval}. Without a heartbeat for {NodeLostAfter}, the other nodes treat this node as lost, and its handlers " +
            "no longer keep jobs from being marked Unroutable. This node marks no job Unroutable until a heartbeat gets " +
            "through. While the failures last, they are logged at Debug as NodeHeartbeatStillFailing, and here again once a minute.")]
    public static partial void NodeHeartbeatFailed(ILogger logger, int failedPasses, TimeSpan interval, TimeSpan nodeLostAfter, Exception exception);

    [LoggerMessage(EventId = 1013, EventName = "NodeHeartbeatStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not record this node's heartbeat (failed in a row: {FailedPasses}); it tries again in {Interval}.")]
    public static partial void NodeHeartbeatStillFailing(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 1014, EventName = "NodeHeartbeatRecovered", Level = LogLevel.Information,
        Message = "Bellhop records this node's heartbeat again, after {FailedPasses} failed heartbeats in a row.")]
    public static partial void NodeHeartbeatRecovered(ILogger logger, int failedPasses);

    [LoggerMessage(EventId = 1015, EventName = "StoreUnreachableAtStartup", Level = LogLevel.Warning,
        Message = "Bellhop could not reach the store while the node is starting (failed attempts in a row: {FailedAttempts}); " +
            "it tries again in {RetryIn}, and keeps trying with longer waits, up to {LongestWait}, until the store answers. " +
            "The host keeps running, the node stays Starting and claims no job, and its health check reports Unhealthy. While " +
            "the failures last, they are logged at Debug as StoreStillUnreachableAtStartup, and here again once a minute.")]
    public static partial void StoreUnreachableAtStartup(ILogger logger, int failedAttempts, TimeSpan retryIn, TimeSpan longestWait, Exception exception);

    [LoggerMessage(EventId = 1016, EventName = "StoreStillUnreachableAtStartup", Level = LogLevel.Debug,
        Message = "Bellhop still could not reach the store while the node is starting (failed attempts in a row: {FailedAttempts}); it tries again in {RetryIn}.")]
    public static partial void StoreStillUnreachableAtStartup(ILogger logger, int failedAttempts, TimeSpan retryIn, Exception exception);

    [LoggerMessage(EventId = 1017, EventName = "StoreReachedAtStartup", Level = LogLevel.Information,
        Message = "Bellhop reached the store after {FailedAttempts} failed attempts in a row, and continues starting the node.")]
    public static partial void StoreReachedAtStartup(ILogger logger, int failedAttempts);

    [LoggerMessage(EventId = 1018, EventName = "ClockSkewDetected", Level = LogLevel.Warning,
        Message = "This node's clock is {Skew} {Direction} the store's clock, more than the ClockSkewThreshold of {Threshold}. " +
            "Bellhop still decides due times, claims and lease expiry by the store's clock; synchronise this machine's clock. " +
            "While the skew lasts, it is logged at Debug as ClockSkewStillDetected, and here again once a minute.")]
    public static partial void ClockSkewDetected(ILogger logger, TimeSpan skew, string direction, TimeSpan threshold);

    [LoggerMessage(EventId = 1019, EventName = "ClockSkewCleared", Level = LogLevel.Information,
        Message = "This node's clock is within the ClockSkewThreshold of {Threshold} of the store's clock again ({Skew} {Direction} it).")]
    public static partial void ClockSkewCleared(ILogger logger, TimeSpan skew, string direction, TimeSpan threshold);

    [LoggerMessage(EventId = 1020, EventName = "NodeHealthWorsened", Level = LogLevel.Warning,
        Message = "Bellhop's health check reports this node {Status}, after {Previous}: {Reasons}.")]
    public static partial void NodeHealthWorsened(ILogger logger, HealthStatus status, HealthStatus previous, string reasons);

    [LoggerMessage(EventId = 1021, EventName = "NodeHealthImproved", Level = LogLevel.Information,
        Message = "Bellhop's health check reports this node {Status}, after {Previous}: {Reasons}.")]
    public static partial void NodeHealthImproved(ILogger logger, HealthStatus status, HealthStatus previous, string reasons);

    [LoggerMessage(EventId = 1022, EventName = "HealthCheckStoreFailed", Level = LogLevel.Warning,
        Message = "Bellhop's health check could not reach the store (failed runs in a row: {FailedRuns}), so it reports " +
            "this node Unhealthy. While the failures last, they are logged at Debug as HealthCheckStoreStillFailing, and here again once a minute.")]
    public static partial void HealthCheckStoreFailed(ILogger logger, int failedRuns, Exception exception);

    [LoggerMessage(EventId = 1023, EventName = "HealthCheckStoreStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop's health check still could not reach the store (failed runs in a row: {FailedRuns}).")]
    public static partial void HealthCheckStoreStillFailing(ILogger logger, int failedRuns, Exception exception);

    [LoggerMessage(EventId = 1024, EventName = "ClockSkewStillDetected", Level = LogLevel.Debug,
        Message = "This node's clock is still {Skew} {Direction} the store's clock, more than the ClockSkewThreshold of {Threshold}.")]
    public static partial void ClockSkewStillDetected(ILogger logger, TimeSpan skew, string direction, TimeSpan threshold);

    [LoggerMessage(EventId = 1025, EventName = "ClockSkewCheckFailed", Level = LogLevel.Debug,
        Message = "Bellhop could not read the store's clock to compare it with this node's; it measures again at the next heartbeat or health check run.")]
    public static partial void ClockSkewCheckFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1026, EventName = "NodeDraining", Level = LogLevel.Information,
        Message = "Bellhop node draining: it claims no new jobs, and the jobs it runs get up to {ShutdownTimeout} to finish. " +
            "Those still running then have their cancellation tokens signalled and are handed back to other nodes.")]
    public static partial void NodeDraining(ILogger logger, TimeSpan shutdownTimeout);

    [LoggerMessage(EventId = 1027, EventName = "NodeStopped", Level = LogLevel.Information,
        Message = "Bellhop node stopped.")]
    public static partial void NodeStopped(ILogger logger);

    [LoggerMessage(EventId = 1028, EventName = "NodeStoppedWhileStarting", Level = LogLevel.Information,
        Message = "The host stopped while the Bellhop node was still starting, so the node stopped without running: it " +
            "makes no further attempt to reach the store, and started no worker and no background duty.")]
    public static partial void NodeStoppedWhileStarting(ILogger logger);

    [LoggerMessage(EventId = 1029, EventName = "SchemaFoundMigrated", Level = LogLevel.Information,
        Message = "Bellhop found the store's schema already migrated to version {SchemaVersion}, by another node or a migration " +
            "script, since this node read version {ReadVersion}; this node applied nothing.")]
    public static partial void SchemaFoundMigrated(ILogger logger, int schemaVersion, int readVersion);

    [LoggerMessage(EventId = 1032, EventName = "QueueDepthReadFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not read the queue depths from the store for the bellhop.queue.depth gauge (failed reads in " +
            "a row: {FailedReads}); the gauge reports the depths it read last, and the next collection tries again. While " +
            "the failures last, they are logged at Debug as QueueDepthReadStillFailing, and here again once a minute.")]
    public static partial void QueueDepthReadFailed(ILogger logger, int failedReads, Exception exception);

    [LoggerMessage(EventId = 1033, EventName = "QueueDepthReadStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not read the queue depths from the store (failed reads in a row: {FailedReads}).")]
    public static partial void QueueDepthReadStillFailing(ILogger logger, int failedReads, Exception exception);

    [LoggerMessage(EventId = 1034, EventName = "QueueDepthReadRecovered", Level = LogLevel.Information,
        Message = "Bellhop reads the queue depths again, after {FailedReads} failed reads in a row.")]
    public static partial void QueueDepthReadRecovered(ILogger logger, int failedReads);

    [LoggerMessage(EventId = 1035, EventName = "NotificationLeaseTaken", Level = LogLevel.Information,
        Message = "This node took the notification lease, so it is the node that evaluates the {RuleCount} notification rules " +
            "and writes their deliveries. The lease lasts {LeaseDuration} and the node renews it every {Interval} while it runs.")]
    public static partial void NotificationLeaseTaken(ILogger logger, TimeSpan leaseDuration, TimeSpan interval, int ruleCount);

    [LoggerMessage(EventId = 1036, EventName = "NotificationLeaseLost", Level = LogLevel.Warning,
        Message = "This node no longer holds the notification lease: the store no longer accepts its lease, which expired " +
            "first, for example during a long pause, and another node may have taken it. The node evaluates no notification " +
            "rule until it takes the lease again, once it is free.")]
    public static partial void NotificationLeaseLost(ILogger logger);

    [LoggerMessage(EventId = 1037, EventName = "NotificationLeaseReleased", Level = LogLevel.Information,
        Message = "This node released the notification lease {Reason}, so another node with the alerts registration can take it at once.")]
    public static partial void NotificationLeaseReleased(ILogger logger, string reason);

    [LoggerMessage(EventId = 1038, EventName = "NotificationCheckFailed", Level = LogLevel.Warning,
        Message = "Bellhop's notification check failed on this node (failed in a row: {FailedPasses}); it tries again every " +
            "{Interval}. A check that cannot renew or take the notification lease evaluates no rule, and once the lease " +
            "expires another node with the alerts registration can take it. While the failures last, they are logged at " +
            "Debug as NotificationCheckStillFailing, and here again once a minute.")]
    public static partial void NotificationCheckFailed(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 1039, EventName = "NotificationCheckStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop's notification check still failed on this node (failed in a row: {FailedPasses}); it tries again in {Interval}.")]
    public static partial void NotificationCheckStillFailing(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 1040, EventName = "NotificationCheckRecovered", Level = LogLevel.Information,
        Message = "Bellhop's notification check works again on this node, after {FailedPasses} failed checks in a row.")]
    public static partial void NotificationCheckRecovered(ILogger logger, int failedPasses);

    [LoggerMessage(EventId = 1041, EventName = "NotificationRulesEvaluated", Level = LogLevel.Debug,
        Message = "Bellhop evaluated the {RuleCount} notification rules on this node, which holds the notification lease.")]
    public static partial void NotificationRulesEvaluated(ILogger logger, int ruleCount);

    [LoggerMessage(EventId = 1042, EventName = "NotificationRulesApplied", Level = LogLevel.Information,
        Message = "Bellhop applied the changed notification rules of configuration section Bellhop:Notifications:Rules without " +
            "a restart. Added: {Added}; changed: {Changed}; removed: {Removed}.")]
    public static partial void NotificationRulesApplied(ILogger logger, string added, string changed, string removed);

    [LoggerMessage(EventId = 1043, EventName = "NotificationRulesRefused", Level = LogLevel.Warning,
        Message = "Bellhop did not apply the changed notification rules of configuration section Bellhop:Notifications:Rules, " +
            "and keeps evaluating every rule as it was. It tries again at each notification check, and logs again only " +
            "when the problems change: {Problems}")]
    public static partial void NotificationRulesRefused(ILogger logger, string problems);

    [LoggerMessage(EventId = 1044, EventName = "NotificationLeaseReleaseFailed", Level = LogLevel.Warning,
        Message = "This node could not release the notification lease as it stopped. The lease ends by itself at {ExpiresAt}, " +
            "by the store's clock, and another node with the alerts registration can take it then.")]
    public static partial void NotificationLeaseReleaseFailed(ILogger logger, DateTimeOffset expiresAt, Exception exception);

    [LoggerMessage(EventId = 1065, EventName = "NotificationAlert", Level = LogLevel.Critical,
        Message = "Bellhop alert {DeliveryId} from notification rule {Rule} for {Subject}: {Message}")]
    public static partial void NotificationAlert(ILogger logger, long deliveryId, string rule, string subject, string message);

    [LoggerMessage(EventId = 1066, EventName = "NotificationDeliverySent", Level = LogLevel.Information,
        Message = "Notification delivery {DeliveryId} of rule {Rule} was sent through channel {Channel} ({ChannelType}) on attempt {Attempt}.")]
    public static partial void NotificationDeliverySent(ILogger logger, long deliveryId, string rule, string channel, string channelType, int attempt);

    [LoggerMessage(EventId = 1067, EventName = "NotificationDeliveryRetrying", Level = LogLevel.Warning,
        Message = "Notification delivery {DeliveryId} of rule {Rule} was not accepted by channel {Channel} ({ChannelType}, host " +
            "{Host}) on attempt {Attempt} of {MaxAttempts}: {Reason} It is tried again in {Delay}.")]
    public static partial void NotificationDeliveryRetrying(
        ILogger logger, long deliveryId, string rule, string channel, string channelType, string host, int attempt, int maxAttempts, string reason, TimeSpan delay);

    [LoggerMessage(EventId = 1068, EventName = "NotificationDeliveryFailed", Level = LogLevel.Error,
        Message = "Notification delivery {DeliveryId} of rule {Rule} failed after {Attempts} attempts and is not tried again. " +
            "Channel {Channel} ({ChannelType}, host {Host}): {Reason}")]
    public static partial void NotificationDeliveryFailed(
        ILogger logger, long deliveryId, string rule, int attempts, string channel, string channelType, string host, string reason);

    [LoggerMessage(EventId = 1069, EventName = "NotificationOutcomeUnrecorded", Level = LogLevel.Warning,
        Message = "Bellhop could not record that notification delivery {DeliveryId} was {Outcome} on attempt {Attempt}: this node " +
            "no longer holds the notification lease, or the delivery is no longer pending. The delivery keeps the attempt it " +
            "claimed, and the node that holds the lease tries it again once its backoff has passed, so the channel may receive " +
            "it more than once; receivers dedupe by the delivery id.")]
    public static partial void NotificationOutcomeUnrecorded(ILogger logger, long deliveryId, string outcome, int attempt);

    [LoggerMessage(EventId = 1070, EventName = "NotificationSendingFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not read the due notification deliveries from the store on this node, which holds the " +
            "notification lease (failed in a row: {FailedPolls}); it tries again every {Interval}. While the failures last, " +
            "they are logged at Debug as NotificationSendingStillFailing, and here again once a minute.")]
    public static partial void NotificationSendingFailed(ILogger logger, int failedPolls, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 1071, EventName = "NotificationSendingStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not read the due notification deliveries from the store (failed in a row: {FailedPolls}); " +
            "it tries again in {Interval}.")]
    public static partial void NotificationSendingStillFailing(ILogger logger, int failedPolls, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 1072, EventName = "NotificationSendingRecovered", Level = LogLevel.Information,
        Message = "Bellhop reads the due notification deliveries again, after {FailedPolls} failed reads in a row.")]
    public static partial void NotificationSendingRecovered(ILogger logger, int failedPolls);

    [LoggerMessage(EventId = 1073, EventName = "NotificationDeliveryWriteFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not write notification delivery {DeliveryId} to the store, to {Write}. The delivery stays as the " +
            "store last recorded it, and is tried again once it is due.")]
    public static partial void NotificationDeliveryWriteFailed(ILogger logger, long deliveryId, string write, Exception exception);

    [LoggerMessage(EventId = 1074, EventName = "NotificationSendingError", Level = LogLevel.Error,
        Message = "Bellhop failed unexpectedly while sending {What} on this node, which holds the notification lease. The " +
            "deliveries stay as the store last recorded them, and are tried again once they are due.")]
    public static partial void NotificationSendingError(ILogger logger, string what, Exception exception);

    [LoggerMessage(EventId = 1075, EventName = "NotificationDeliveryCreated", Level = LogLevel.Debug,
        Message = "Notification rule {Rule} fired for {Subject}, and Bellhop created delivery {DeliveryId} {Outcome}.")]
    public static partial void NotificationDeliveryCreated(ILogger logger, string rule, string subject, long deliveryId, string outcome);

    [LoggerMessage(EventId = 1076, EventName = "NotificationDigestCreated", Level = LogLevel.Information,
        Message = "The cooldown of notification rule {Rule} ended, and Bellhop created digest delivery {DeliveryId}: the rule's " +
            "cap suppressed {SuppressedDeliveries} deliveries for {SuppressedSubjects} subjects during it. The digest is sent " +
            "through the rule's channel like any delivery.")]
    public static partial void NotificationDigestCreated(ILogger logger, string rule, long deliveryId, int suppressedDeliveries, int suppressedSubjects);

    // 1077 was NotificationDeadLettersDropped, of the in-process dead-letter queue the store's events replaced; an id is
    // never given to another event.

    [LoggerMessage(EventId = 1078, EventName = "NotificationRuleStarted", Level = LogLevel.Information,
        Message = "Notification rule {Rule}, which watches {Trigger}, was evaluated for the first time with its name, trigger, " +
            "threshold and tolerance, and starts now: it alerts the events the store records from now on, not those it " +
            "recorded before.")]
    public static partial void NotificationRuleStarted(ILogger logger, string rule, NotificationTrigger trigger);

    [LoggerMessage(EventId = 1079, EventName = "NotificationRuleEvaluationFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not evaluate notification rule {Rule} on this node, which holds the notification lease " +
            "(failed checks in a row: {FailedChecks}). The other rules are evaluated; this one is evaluated again at the next " +
            "notification check, which alerts the events it has not alerted yet. While the failures last, they are logged at " +
            "Debug as NotificationRuleEvaluationStillFailing, and here again once a minute.")]
    public static partial void NotificationRuleEvaluationFailed(ILogger logger, string rule, int failedChecks, Exception exception);

    [LoggerMessage(EventId = 1080, EventName = "NodeStopNotRecorded", Level = LogLevel.Warning,
        Message = "Bellhop could not record in the store that this node stopped cleanly, so a notification rule that watches " +
            "nodes reports it lost once {NodeLostAfter} has passed since its last heartbeat.")]
    public static partial void NodeStopNotRecorded(ILogger logger, TimeSpan nodeLostAfter, Exception exception);

    [LoggerMessage(EventId = 1081, EventName = "NotificationRuleEvaluationStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not evaluate notification rule {Rule} on this node (failed checks in a row: {FailedChecks}).")]
    public static partial void NotificationRuleEvaluationStillFailing(ILogger logger, string rule, int failedChecks, Exception exception);

    [LoggerMessage(EventId = 1082, EventName = "NotificationRuleEvaluationRecovered", Level = LogLevel.Information,
        Message = "Bellhop evaluates notification rule {Rule} again on this node, after {FailedChecks} failed checks in a row.")]
    public static partial void NotificationRuleEvaluationRecovered(ILogger logger, string rule, int failedChecks);

    [LoggerMessage(EventId = 1149, EventName = "NodeSampleWriteFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not write this node's metrics sample (failed in a row: {FailedSamples}); the sample is dropped, " +
            "so the dashboard's nodes page shows a gap, and the next is taken in {Interval}. Jobs are not affected. While the " +
            "failures last, they are logged at Debug as NodeSampleWriteStillFailing, and here again once a minute.")]
    public static partial void NodeSampleWriteFailed(ILogger logger, int failedSamples, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 1150, EventName = "NodeSampleWriteStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not write this node's metrics sample (failed in a row: {FailedSamples}); the next is taken in {Interval}.")]
    public static partial void NodeSampleWriteStillFailing(ILogger logger, int failedSamples, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 1151, EventName = "NodeSampleWriteRecovered", Level = LogLevel.Information,
        Message = "Bellhop writes this node's metrics samples again, after {FailedSamples} samples in a row could not be written.")]
    public static partial void NodeSampleWriteRecovered(ILogger logger, int failedSamples);

    [LoggerMessage(EventId = 1152, EventName = "NodeSamplesRemoved", Level = LogLevel.Debug,
        Message = "Retention cleanup on this node removed {Removed} node metrics samples taken more than NodeSampleRetention " +
            "({Retention}) ago.")]
    public static partial void NodeSamplesRemoved(ILogger logger, int removed, TimeSpan retention);

    [LoggerMessage(EventId = 1153, EventName = "NodeSamplingEnded", Level = LogLevel.Error,
        Message = "Bellhop stopped taking this node's metrics samples after an unexpected failure; the dashboard's nodes page " +
            "shows no new figures for this node until it restarts. Jobs are not affected.")]
    public static partial void NodeSamplingEnded(ILogger logger, Exception exception);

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

    [LoggerMessage(EventId = 2004, EventName = "DuplicateJobIgnored", Level = LogLevel.Debug,
        Message = "No job \"{JobName}\" was created: the active job {ExistingJobId} holds its unique key, so the call " +
            "returned that job's id, as the duplicate policy {Policy} asks.")]
    public static partial void DuplicateJobIgnored(ILogger logger, string jobName, JobId existingJobId, DuplicatePolicy policy);

    [LoggerMessage(EventId = 2005, EventName = "DuplicateJobRescheduled", Level = LogLevel.Debug,
        Message = "No job \"{JobName}\" was created: the scheduled job {ExistingJobId} holds its unique key, so its " +
            "scheduledAt moved to the requested time, as the duplicate policy ReplaceSchedule asks.")]
    public static partial void DuplicateJobRescheduled(ILogger logger, string jobName, JobId existingJobId);

    [LoggerMessage(EventId = 2006, EventName = "DuplicateJobRejected", Level = LogLevel.Debug,
        Message = "No job \"{JobName}\" was created: the active job {ExistingJobId} holds its unique key, so the call " +
            "fails, as the duplicate policy Error asks.")]
    public static partial void DuplicateJobRejected(ILogger logger, string jobName, JobId existingJobId);

    [LoggerMessage(EventId = 2007, EventName = "JobRequeued", Level = LogLevel.Information,
        Message = "Job {JobId} (\"{JobName}\") was requeued from {FromState} by node {Node}: it is enqueued again at attempt 0, " +
            "with its cancellation request cleared.")]
    public static partial void JobRequeued(ILogger logger, JobId jobId, string jobName, JobState fromState, string node);

    [LoggerMessage(EventId = 2008, EventName = "JobRequeueRefused", Level = LogLevel.Debug,
        Message = "Job {JobId} (\"{JobName}\") was not requeued and is unchanged: {Outcome}. The call fails.")]
    public static partial void JobRequeueRefused(ILogger logger, JobId jobId, string jobName, JobRequeueOutcome outcome);

    [LoggerMessage(EventId = 2009, EventName = "JobRequeueFailed", Level = LogLevel.Error,
        Message = "Bellhop could not requeue job {JobId}. The failure is thrown to the caller. When the store failed or did " +
            "not answer, the job may still have been requeued; a call made again then fails, because the job is no longer finished.")]
    public static partial void JobRequeueFailed(ILogger logger, JobId jobId, Exception exception);

    [LoggerMessage(EventId = 2014, EventName = "DeadLettersRequeued", Level = LogLevel.Information,
        Message = "Node {Node} requeued {Requeued} dead-lettered jobs that matched a bulk requeue; it skipped " +
            "{SkippedStateChanged} that were no longer dead-lettered and {SkippedKeyHeld} whose unique key another active job holds.")]
    public static partial void DeadLettersRequeued(ILogger logger, string node, int requeued, int skippedStateChanged, int skippedKeyHeld);

    [LoggerMessage(EventId = 2015, EventName = "DeadLetterRequeueFailed", Level = LogLevel.Error,
        Message = "Bellhop could not finish a bulk requeue of dead-lettered jobs. The failure is thrown to the caller. " +
            "Before it, node {Node} requeued {Requeued} and skipped {SkippedStateChanged} that were no longer " +
            "dead-lettered and {SkippedKeyHeld} whose unique key is held; those stay as they are, and the rest are still " +
            "dead-lettered, so calling again requeues them. The failure came while requeuing job {JobId} (none: while " +
            "reading the matching jobs).")]
    public static partial void DeadLetterRequeueFailed(
        ILogger logger, string node, int requeued, int skippedStateChanged, int skippedKeyHeld, string jobId, Exception exception);

    [LoggerMessage(EventId = 2016, EventName = "JobDeleted", Level = LogLevel.Information,
        Message = "Job {JobId} (\"{JobName}\") was deleted from {State} by node {Node}, with its history, parameters, " +
            "captured logs and tags.")]
    public static partial void JobDeleted(ILogger logger, JobId jobId, string jobName, JobState state, string node);

    [LoggerMessage(EventId = 2017, EventName = "JobDeleteRefused", Level = LogLevel.Debug,
        Message = "Job {JobId} (\"{JobName}\") was not deleted because it is processing; it must be cancelled first. The call fails.")]
    public static partial void JobDeleteRefused(ILogger logger, JobId jobId, string jobName);

    [LoggerMessage(EventId = 2018, EventName = "JobDeleteFailed", Level = LogLevel.Error,
        Message = "Bellhop could not delete job {JobId}. The failure is thrown to the caller. When the store failed or did " +
            "not answer, the job may still have been deleted; calling again is safe.")]
    public static partial void JobDeleteFailed(ILogger logger, JobId jobId, Exception exception);

    [LoggerMessage(EventId = 2486, EventName = "TaggedJobsActed", Level = LogLevel.Information,
        Message = "Node {Node} ran a bulk {Action} of the jobs tagged {Tag}: of the {Count} it took, which had the tag when " +
            "it started, it changed {Changed} and skipped {Skipped}, {SkippedKeyHeld} of them because another active job " +
            "holds their unique key. One action takes at most 1000 jobs; those after job {Next} are left for an action that " +
            "starts after it (none: no job was left).")]
    public static partial void TaggedJobsActed(
        ILogger logger, string node, string action, string tag, int count, int changed, int skipped, int skippedKeyHeld, string next);

    [LoggerMessage(EventId = 2487, EventName = "TaggedJobsActionFailed", Level = LogLevel.Error,
        Message = "Bellhop could not finish a bulk {Action} of the jobs tagged {Tag}. The failure is thrown to the caller. " +
            "Before it, node {Node} changed {Changed} and skipped {Skipped} ({SkippedKeyHeld} because their unique key is " +
            "held); those stay as they are, and the jobs after them are unchanged, so running the action again is safe: it " +
            "skips the jobs already changed. The failure came at job {JobId}, which may or may not have been changed (none: " +
            "while reading the tagged jobs).")]
    public static partial void TaggedJobsActionFailed(
        ILogger logger, string action, string tag, string node, int changed, int skipped, int skippedKeyHeld, string jobId, Exception exception);

    [LoggerMessage(EventId = 2488, EventName = "TaggedJobsActionStopped", Level = LogLevel.Warning,
        Message = "A bulk {Action} of the jobs tagged {Tag} on node {Node} was stopped before it finished, as its caller " +
            "cancelled it or the node is stopping. Before it, the action changed {Changed} and skipped {Skipped} " +
            "({SkippedKeyHeld} because their unique key is held); those stay as they are, and the jobs after them are " +
            "unchanged, so running the action again is safe. It stopped at job {JobId}, which may or may not have been " +
            "changed (none: while reading the tagged jobs).")]
    public static partial void TaggedJobsActionStopped(
        ILogger logger, string action, string tag, string node, int changed, int skipped, int skippedKeyHeld, string jobId);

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

    [LoggerMessage(EventId = 2019, EventName = "JobCompletionLeaseRenewed", Level = LogLevel.Warning,
        Message = "The lease of job {JobId} (\"{JobName}\") ran out while Bellhop still could not mark it {Outcome} " +
            "(tries so far: {Attempts}), but the store still held the job under this run's claim, so Bellhop renewed the " +
            "lease, to {LeaseExpiresAt:O}, and tries the write again until the renewed lease runs out.")]
    public static partial void JobCompletionLeaseRenewed(
        ILogger logger, JobId jobId, string jobName, string outcome, int attempts, DateTimeOffset leaseExpiresAt);

    [LoggerMessage(EventId = 2020, EventName = "JobClaimed", Level = LogLevel.Debug,
        Message = "Bellhop claimed job {JobId} (\"{JobName}\"), attempt {Attempt}; its lease ends at {LeaseExpiresAt:O} unless it is renewed.")]
    public static partial void JobClaimed(ILogger logger, JobId jobId, string jobName, int attempt, DateTimeOffset? leaseExpiresAt);

    [LoggerMessage(EventId = 2021, EventName = "JobSucceeded", Level = LogLevel.Debug,
        Message = "Job {JobId} (\"{JobName}\") succeeded at attempt {Attempt}.")]
    public static partial void JobSucceeded(ILogger logger, JobId jobId, string jobName, int attempt);

    [LoggerMessage(EventId = 2022, EventName = "JobExecutionFailed", Level = LogLevel.Warning,
        Message = "Job {JobId} (\"{JobName}\") failed at attempt {Attempt} of {MaxAttempts}: its handler or execution " +
            "middleware threw, or could not be created or given the job. The job is retried or dead-lettered; the next " +
            "entry for it says which.")]
    public static partial void JobExecutionFailed(ILogger logger, JobId jobId, string jobName, int attempt, int maxAttempts, Exception exception);

    [LoggerMessage(EventId = 2023, EventName = "ClaimFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not claim jobs (failed claims in a row: {FailedPasses}); it tries again every {Interval}. " +
            "Enqueued jobs wait until a claim succeeds. While the failures last, they are logged at Debug as " +
            "ClaimStillFailing, and here again once a minute.")]
    public static partial void ClaimFailed(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2024, EventName = "ClaimStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not claim jobs (failed claims in a row: {FailedPasses}); it tries again in {Interval}.")]
    public static partial void ClaimStillFailing(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2025, EventName = "ClaimRecovered", Level = LogLevel.Information,
        Message = "Bellhop claims jobs again, after {FailedPasses} failed claims in a row.")]
    public static partial void ClaimRecovered(ILogger logger, int failedPasses);

    [LoggerMessage(EventId = 2026, EventName = "LeaseRenewalFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not renew the lease of job {JobId}; it tries again in {Interval}. If no renewal reaches " +
            "the store before the lease ends, another node may run the job again. Further failures for this job are " +
            "logged at Debug as LeaseRenewalStillFailing.")]
    public static partial void LeaseRenewalFailed(ILogger logger, JobId jobId, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2027, EventName = "LeaseRenewalStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not renew the lease of job {JobId}; it tries again in {Interval}.")]
    public static partial void LeaseRenewalStillFailing(ILogger logger, JobId jobId, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2028, EventName = "LeaseRenewalRefused", Level = LogLevel.Warning,
        Message = "The store refused to renew the lease of job {JobId}: it no longer has the job processing under this " +
            "run's claim, for example because the lease ended and a node took the job back. This run is stale: Bellhop " +
            "stops renewing it, the handler keeps running, and its result and progress will not be recorded.")]
    public static partial void LeaseRenewalRefused(ILogger logger, JobId jobId);

    [LoggerMessage(EventId = 2029, EventName = "LeaseRenewed", Level = LogLevel.Debug,
        Message = "Bellhop renewed the lease of job {JobId}; it now ends at {LeaseExpiresAt:O}.")]
    public static partial void LeaseRenewed(ILogger logger, JobId jobId, DateTimeOffset leaseExpiresAt);

    [LoggerMessage(EventId = 2030, EventName = "LeaseRenewalRecovered", Level = LogLevel.Information,
        Message = "Bellhop renewed the lease of job {JobId} again, after failed renewals; it now ends at {LeaseExpiresAt:O}.")]
    public static partial void LeaseRenewalRecovered(ILogger logger, JobId jobId, DateTimeOffset leaseExpiresAt);

    [LoggerMessage(EventId = 2031, EventName = "JobCompletionFailed", Level = LogLevel.Warning,
        Message = "The attempt of job {JobId} (\"{JobName}\") ended, but Bellhop could not mark the job {Outcome}. It " +
            "tries again every {Interval} while the job's lease lasts; further failures are logged at Debug as " +
            "JobCompletionStillFailing.")]
    public static partial void JobCompletionFailed(ILogger logger, JobId jobId, string jobName, string outcome, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2032, EventName = "JobCompletionStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not mark job {JobId} {Outcome} (tries so far: {Attempts}).")]
    public static partial void JobCompletionStillFailing(ILogger logger, JobId jobId, string outcome, int attempts, Exception exception);

    [LoggerMessage(EventId = 2033, EventName = "JobCompletionAbandoned", Level = LogLevel.Error,
        Message = "Bellhop gave up marking job {JobId} (\"{JobName}\") {Outcome} after {Attempts} tries: {Reason}. The " +
            "run's outcome is not recorded: the job runs again once its lease is recovered, unless a node has taken it " +
            "back already.")]
    public static partial void JobCompletionAbandoned(
        ILogger logger, JobId jobId, string jobName, string outcome, int attempts, string reason, Exception exception);

    [LoggerMessage(EventId = 2034, EventName = "JobCompletionRefused", Level = LogLevel.Warning,
        Message = "The attempt of job {JobId} (\"{JobName}\") ended, but the store refused to mark it {Outcome}: it no " +
            "longer has the job processing under this run's claim, for example because the lease ended and a node took the " +
            "job back. This run is stale, so its result is discarded and the job is left as the store has it.")]
    public static partial void JobCompletionRefused(ILogger logger, JobId jobId, string jobName, string outcome);

    [LoggerMessage(EventId = 2035, EventName = "ExecutionScopeDisposalFailed", Level = LogLevel.Error,
        Message = "A service of the execution of job {JobId} (\"{JobName}\") threw while its dependency-injection scope " +
            "was disposed. The handler's outcome stands.")]
    public static partial void ExecutionScopeDisposalFailed(ILogger logger, JobId jobId, string jobName, Exception exception);

    [LoggerMessage(EventId = 2036, EventName = "JobRunFailed", Level = LogLevel.Error,
        Message = "Bellhop failed while running job {JobId} (\"{JobName}\"), outside its handler. Its slot is given back; " +
            "the job is left as the store has it.")]
    public static partial void JobRunFailed(ILogger logger, JobId jobId, string jobName, Exception exception);

    [LoggerMessage(EventId = 2037, EventName = "WorkerStoppedWithRunningJobs", Level = LogLevel.Warning,
        Message = "The host stopped waiting for the Bellhop worker before ShutdownTimeout ({ShutdownTimeout}) had passed, " +
            "while {Count} jobs were still running, so their cancellation tokens are signalled and their jobs handed back " +
            "now. Give the host's shutdown limit (HostOptions.ShutdownTimeout) a few seconds more than Bellhop:ShutdownTimeout.")]
    public static partial void WorkerStoppedWithRunningJobs(ILogger logger, int count, TimeSpan shutdownTimeout);

    [LoggerMessage(EventId = 2038, EventName = "NothingToClaim", Level = LogLevel.Warning,
        Message = "The Bellhop worker claims no jobs, because no job is registered on this node. Register jobs with " +
            "AddJob or AddJobsFromAssemblyContaining; the background duties still run.")]
    public static partial void NothingToClaim(ILogger logger);

    [LoggerMessage(EventId = 2039, EventName = "CancellationCheckFailedAtShutdown", Level = LogLevel.Warning,
        Message = "Bellhop could not read which of this draining node's jobs have a cancellation request, so its shutdown " +
            "check decides with the requests it read before. A job whose request it missed is not handed back: the store " +
            "refuses that, and the job ends when its lease does: cancelled, or dead-lettered at its last attempt.")]
    public static partial void CancellationCheckFailedAtShutdown(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2040, EventName = "QueuePaused", Level = LogLevel.Information,
        Message = "Queue \"{Queue}\" is paused: no node claims its jobs until it is resumed. Jobs already running keep running.")]
    public static partial void QueuePaused(ILogger logger, string queue);

    [LoggerMessage(EventId = 2041, EventName = "QueueResumed", Level = LogLevel.Information,
        Message = "Queue \"{Queue}\" is resumed: workers serving it claim its jobs again.")]
    public static partial void QueueResumed(ILogger logger, string queue);

    [LoggerMessage(EventId = 2042, EventName = "QueueConcurrencyLimitSet", Level = LogLevel.Information,
        Message = "Queue \"{Queue}\" now has concurrency limit {Limit} across all nodes.")]
    public static partial void QueueConcurrencyLimitSet(ILogger logger, string queue, string limit);

    [LoggerMessage(EventId = 2043, EventName = "MaintenanceStarted", Level = LogLevel.Information,
        Message = "The maintenance pause is on: no node claims any job until it is turned off. Jobs already running keep " +
            "running, and due jobs are still enqueued.")]
    public static partial void MaintenanceStarted(ILogger logger);

    [LoggerMessage(EventId = 2044, EventName = "MaintenanceEnded", Level = LogLevel.Information,
        Message = "The maintenance pause is off: workers claim again from every queue that is not paused.")]
    public static partial void MaintenanceEnded(ILogger logger);

    [LoggerMessage(EventId = 2045, EventName = "QueueUnchanged", Level = LogLevel.Debug,
        Message = "Queue \"{Queue}\" already was {State}; nothing changed.")]
    public static partial void QueueUnchanged(ILogger logger, string queue, string state);

    [LoggerMessage(EventId = 2046, EventName = "MaintenanceUnchanged", Level = LogLevel.Debug,
        Message = "The maintenance pause already was {State}; nothing changed.")]
    public static partial void MaintenanceUnchanged(ILogger logger, string state);

    [LoggerMessage(EventId = 2047, EventName = "ProcessingControlFailed", Level = LogLevel.Error,
        Message = "Bellhop could not {Action}. The failure is thrown to the caller. When the store failed or did not " +
            "answer, the change may still have been made; calling again is safe.")]
    public static partial void ProcessingControlFailed(ILogger logger, string action, Exception exception);

    [LoggerMessage(EventId = 2048, EventName = "JobCompletionLeaseRenewalFailed", Level = LogLevel.Warning,
        Message = "The lease of job {JobId} (\"{JobName}\") ran out while Bellhop still could not mark it {Outcome} " +
            "(tries so far: {Attempts}), and renewing the lease failed too. The renewal may still have been applied, so " +
            "Bellhop tries the write again until the lease it may have given runs out.")]
    public static partial void JobCompletionLeaseRenewalFailed(
        ILogger logger, JobId jobId, string jobName, string outcome, int attempts, Exception exception);

    [LoggerMessage(EventId = 2050, EventName = "JobEventObserverFailed", Level = LogLevel.Error,
        Message = "The job events observer {Observer} threw from {Event} for job {JobId}. The job is unchanged, and the " +
            "other observers are still called.")]
    public static partial void JobEventObserverFailed(ILogger logger, JobId jobId, string @event, string observer, Exception exception);

    [LoggerMessage(EventId = 2051, EventName = "JobEventObserversUnresolved", Level = LogLevel.Error,
        Message = "Bellhop could not resolve the job events observers for {Event} of job {JobId}, so none was called for " +
            "it. The job is unchanged.")]
    public static partial void JobEventObserversUnresolved(ILogger logger, JobId jobId, string @event, Exception exception);

    [LoggerMessage(EventId = 2052, EventName = "JobEventScopeDisposalFailed", Level = LogLevel.Error,
        Message = "A service of the job events observers threw while the scope of {Event} for job {JobId} was disposed. " +
            "The job is unchanged.")]
    public static partial void JobEventScopeDisposalFailed(ILogger logger, JobId jobId, string @event, Exception exception);

    [LoggerMessage(EventId = 2053, EventName = "HandlerNotCalled", Level = LogLevel.Debug,
        Message = "The execution middleware of job {JobId} (\"{JobName}\") returned without calling the handler, so the " +
            "handler did not run; the execution counts as succeeded.")]
    public static partial void HandlerNotCalled(ILogger logger, JobId jobId, string jobName);

    [LoggerMessage(EventId = 2054, EventName = "StoredTraceContextInvalid", Level = LogLevel.Warning,
        Message = "The trace context stored on job {JobId} is not a valid W3C trace context, so the job runs without one. " +
            "Another writer stored it; Bellhop stores only valid ones.")]
    public static partial void StoredTraceContextInvalid(ILogger logger, JobId jobId);

    [LoggerMessage(EventId = 2055, EventName = "StoredParametersInvalid", Level = LogLevel.Warning,
        Message = "{Count} parameters stored on job {JobId} are not ones a store can keep, so the run does not see them, " +
            "and a success write that stores parameters leaves them out. Another writer stored them; Bellhop stores only valid ones.")]
    public static partial void StoredParametersInvalid(ILogger logger, JobId jobId, int count);

    // 2056 was NotificationDeadLetterNotQueued, of the in-process dead-letter queue the store's events replaced; an id is
    // never given to another event.

    [LoggerMessage(EventId = 2060, EventName = "JobsUnroutable", Level = LogLevel.Warning,
        Message = "{Count} jobs named \"{JobName}\" in queue \"{Queue}\" waited longer than {UnroutableAfter} and no running " +
            "worker node has a handler for that name, so they are now Unroutable (job ids, at most {Shown}: {JobIds}). They " +
            "are not failed, retried or deleted; they are enqueued again when a worker node with a handler for that name or " +
            "one of its aliases runs. Check the name for a typo, or register the job on a worker. Each job is logged at Debug " +
            "as JobUnroutable.")]
    public static partial void JobsUnroutable(
        ILogger logger, int count, string jobName, string queue, TimeSpan unroutableAfter, int shown, string jobIds);

    [LoggerMessage(EventId = 2061, EventName = "UnroutableJobsReturned", Level = LogLevel.Information,
        Message = "Bellhop enqueued {Count} Unroutable jobs again, because this node has a handler for their names.")]
    public static partial void UnroutableJobsReturned(ILogger logger, int count);

    [LoggerMessage(EventId = 2062, EventName = "UnroutableSweepFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not look for jobs that no worker node can run (failed passes in a row: {FailedPasses}); it " +
            "tries again in {Interval}. Until a pass succeeds, such jobs stay Enqueued. A pass whose answer was lost may " +
            "still have marked some jobs Unroutable; they are not reported as JobsUnroutable, so look for Unroutable jobs " +
            "and their histories in the store. While the failures last, they are logged at Debug as " +
            "UnroutableSweepStillFailing, and here again once a minute.")]
    public static partial void UnroutableSweepFailed(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2063, EventName = "UnroutableSweepStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not look for jobs that no worker node can run (failed passes in a row: {FailedPasses}); it tries again in {Interval}.")]
    public static partial void UnroutableSweepStillFailing(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2064, EventName = "UnroutableSweepRecovered", Level = LogLevel.Information,
        Message = "Bellhop looks for jobs that no worker node can run again, after {FailedPasses} failed passes in a row.")]
    public static partial void UnroutableSweepRecovered(ILogger logger, int failedPasses);

    [LoggerMessage(EventId = 2065, EventName = "UnroutableReturnFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not enqueue again the Unroutable jobs this node has a handler for (failed passes in a row: " +
            "{FailedPasses}); it tries again in {Interval}. Until a pass succeeds, those jobs stay Unroutable. While the " +
            "failures last, they are logged at Debug as UnroutableReturnStillFailing, and here again once a minute.")]
    public static partial void UnroutableReturnFailed(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2066, EventName = "UnroutableReturnStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not enqueue again the Unroutable jobs this node has a handler for (failed passes in a row: {FailedPasses}); it tries again in {Interval}.")]
    public static partial void UnroutableReturnStillFailing(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2067, EventName = "UnroutableReturnRecovered", Level = LogLevel.Information,
        Message = "Bellhop enqueues again the Unroutable jobs this node has a handler for, after {FailedPasses} failed passes in a row.")]
    public static partial void UnroutableReturnRecovered(ILogger logger, int failedPasses);

    [LoggerMessage(EventId = 2068, EventName = "JobUnroutable", Level = LogLevel.Debug,
        Message = "Job {JobId} (\"{JobName}\") in queue \"{Queue}\" waited longer than {UnroutableAfter} and no running worker " +
            "node has a handler for its name, so it is now Unroutable.")]
    public static partial void JobUnroutable(ILogger logger, JobId jobId, string jobName, string queue, TimeSpan unroutableAfter);

    [LoggerMessage(EventId = 2080, EventName = "JobInterrupted", Level = LogLevel.Warning,
        Message = "The lease of job {JobId} (\"{JobName}\") ended at attempt {Attempt} of {MaxAttempts} without a renewal, " +
            "by the store's clock, so its run is taken to be lost: its node crashed, was cut off from the store or stalled. " +
            "The job is enqueued again with the attempt counted. If that run is still going, its writes are refused.")]
    public static partial void JobInterrupted(ILogger logger, JobId jobId, string jobName, int attempt, int maxAttempts);

    [LoggerMessage(EventId = 2081, EventName = "LeaseRecoveryFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not look for jobs whose lease has ended (failed passes in a row: {FailedPasses}); it " +
            "tries again every {Interval}. Jobs of lost nodes stay processing until a pass succeeds. A pass whose answer " +
            "was lost may still have taken some jobs back, which are then neither logged nor raised as events; their " +
            "histories show it. While the failures last, they are logged at Debug as LeaseRecoveryStillFailing, and " +
            "here again once a minute.")]
    public static partial void LeaseRecoveryFailed(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2082, EventName = "LeaseRecoveryStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not look for jobs whose lease has ended (failed passes in a row: {FailedPasses}); it tries again in {Interval}.")]
    public static partial void LeaseRecoveryStillFailing(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2083, EventName = "LeaseRecoveryRecovered", Level = LogLevel.Information,
        Message = "Bellhop looks for jobs whose lease has ended again, after {FailedPasses} failed passes in a row.")]
    public static partial void LeaseRecoveryRecovered(ILogger logger, int failedPasses);

    [LoggerMessage(EventId = 2084, EventName = "StaleProgressRefused", Level = LogLevel.Warning,
        Message = "The store refused a progress report of job {JobId}, as this run no longer holds the job: its lease was " +
            "lost or the job left processing. The report is dropped, and the run's later reports are dropped without a " +
            "store call or a log entry.")]
    public static partial void StaleProgressRefused(ILogger logger, JobId jobId);

    [LoggerMessage(EventId = 2070, EventName = "JobRetryScheduled", Level = LogLevel.Information,
        Message = "Job {JobId} (\"{JobName}\") was marked failed after attempt {Attempt} of {MaxAttempts}; it is enqueued " +
            "again {RetryDelay} from now, by the store's clock.")]
    public static partial void JobRetryScheduled(ILogger logger, JobId jobId, string jobName, int attempt, int maxAttempts, TimeSpan retryDelay);

    [LoggerMessage(EventId = 2071, EventName = "JobDeadLettered", Level = LogLevel.Error,
        Message = "Job {JobId} (\"{JobName}\") was dead-lettered after attempt {Attempt} of {MaxAttempts} ({Reason}). It " +
            "does not run again unless it is requeued; its failed attempts are stored with it.")]
    public static partial void JobDeadLettered(ILogger logger, JobId jobId, string jobName, int attempt, int maxAttempts, JobTransitionReason reason);

    [LoggerMessage(EventId = 2072, EventName = "RetryPolicyFailed", Level = LogLevel.Error,
        Message = "The retry policy could not be resolved or threw while deciding about job {JobId} (\"{JobName}\"). The " +
            "job is retried after its backoff, as if the policy had allowed it.")]
    public static partial void RetryPolicyFailed(ILogger logger, JobId jobId, string jobName, Exception exception);

    [LoggerMessage(EventId = 2073, EventName = "RetryPolicyScopeDisposalFailed", Level = LogLevel.Error,
        Message = "A service of the retry policy threw while the scope of its decision about job {JobId} (\"{JobName}\") " +
            "was disposed. The decision stands.")]
    public static partial void RetryPolicyScopeDisposalFailed(ILogger logger, JobId jobId, string jobName, Exception exception);

    [LoggerMessage(EventId = 2074, EventName = "StoredRetryDelaysInvalid", Level = LogLevel.Warning,
        Message = "The retry delays stored on job {JobId} are not ones Bellhop accepts, so the default delays are used. " +
            "Another writer stored them; Bellhop stores only valid ones.")]
    public static partial void StoredRetryDelaysInvalid(ILogger logger, JobId jobId);

    [LoggerMessage(EventId = 2090, EventName = "JobTimeoutSignalled", Level = LogLevel.Warning,
        Message = "Job {JobId} (\"{JobName}\") ran longer than its timeout of {Timeout} at attempt {Attempt}, so its " +
            "handler's cancellation token was signalled. A handler still running {GracePeriod} later is abandoned, and the " +
            "attempt fails with reason Timeout.")]
    public static partial void JobTimeoutSignalled(ILogger logger, JobId jobId, string jobName, int attempt, TimeSpan timeout, TimeSpan gracePeriod);

    [LoggerMessage(EventId = 2091, EventName = "JobTimedOut", Level = LogLevel.Warning,
        Message = "Job {JobId} (\"{JobName}\") timed out at attempt {Attempt} of {MaxAttempts}: its handler threw " +
            "OperationCanceledException after its timeout signalled its token. The job is retried or dead-lettered; the " +
            "next entry for it says which.")]
    public static partial void JobTimedOut(ILogger logger, JobId jobId, string jobName, int attempt, int maxAttempts, Exception exception);

    [LoggerMessage(EventId = 2092, EventName = "HandlerAbandoned", Level = LogLevel.Warning,
        Message = "Job {JobId} (\"{JobName}\") timed out at attempt {Attempt} of {MaxAttempts}: its handler was still " +
            "running {GracePeriod} after its timeout signalled its token, so node {Node} abandoned it. The handler keeps " +
            "running in the process, outside the node's concurrency limit, and whatever it returns or throws is ignored. " +
            "The job is retried, dead-lettered, or cancelled when its cancellation was requested; the next entry for it says which.")]
    public static partial void HandlerAbandoned(ILogger logger, JobId jobId, string jobName, int attempt, int maxAttempts, TimeSpan gracePeriod, string node);

    [LoggerMessage(EventId = 2093, EventName = "StoredTimeoutInvalid", Level = LogLevel.Warning,
        Message = "The timeout stored on job {JobId} is not one Bellhop accepts, so DefaultJobTimeout ({Timeout}) is " +
            "used. Another writer stored it; Bellhop stores only valid ones.")]
    public static partial void StoredTimeoutInvalid(ILogger logger, JobId jobId, TimeSpan timeout);

    [LoggerMessage(EventId = 2094, EventName = "ShutdownTimeoutPassed", Level = LogLevel.Warning,
        Message = "ShutdownTimeout ({ShutdownTimeout}) passed while {Count} jobs were still running on this draining node, " +
            "so their cancellation tokens are signalled and their jobs handed back to other nodes. The node stops without " +
            "waiting for those handlers.")]
    public static partial void ShutdownTimeoutPassed(ILogger logger, int count, TimeSpan shutdownTimeout);

    [LoggerMessage(EventId = 2095, EventName = "JobReleasedAtShutdown", Level = LogLevel.Information,
        Message = "Node {Node} handed back job {JobId} (\"{JobName}\") at shutdown: its handler had not finished attempt " +
            "{Attempt}, so the job is enqueued again with that attempt not counted, and any node can claim it now. A handler " +
            "that keeps running here is not stopped, and whatever it returns or throws is ignored.")]
    public static partial void JobReleasedAtShutdown(ILogger logger, JobId jobId, string jobName, int attempt, string node);

    [LoggerMessage(EventId = 2096, EventName = "JobReleaseRefused", Level = LogLevel.Warning,
        Message = "The store did not hand back job {JobId} (\"{JobName}\") at shutdown: it no longer has the job " +
            "processing under this run's claim, for example because the lease ended and a node took the job back. The job " +
            "is left as the store has it.")]
    public static partial void JobReleaseRefused(ILogger logger, JobId jobId, string jobName);

    [LoggerMessage(EventId = 2097, EventName = "JobReleaseFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not hand back job {JobId} (\"{JobName}\") at shutdown, and does not try again, so a " +
            "store outage does not hold up the stop. The job stays processing until its lease ends, at most {LeaseDuration} " +
            "after its last renewal, and is then taken back with the attempt counted.")]
    public static partial void JobReleaseFailed(ILogger logger, JobId jobId, string jobName, TimeSpan leaseDuration, Exception exception);

    [LoggerMessage(EventId = 2098, EventName = "TimedOutJobLeftAtShutdown", Level = LogLevel.Warning,
        Message = "Job {JobId} (\"{JobName}\") had timed out at attempt {Attempt} of {MaxAttempts} and its handler was " +
            "still within TimeoutGracePeriod when ShutdownTimeout passed, so it is not handed back, and the attempt counts: " +
            "it fails with reason Timeout if the handler still ends in this process, and is taken back once its lease ends otherwise.")]
    public static partial void TimedOutJobLeftAtShutdown(ILogger logger, JobId jobId, string jobName, int attempt, int maxAttempts);

    [LoggerMessage(EventId = 2075, EventName = "JobCancelled", Level = LogLevel.Information,
        Message = "Job {JobId} (\"{JobName}\") was cancelled from {FromState} by node {Node}. It does not run again.")]
    public static partial void JobCancelled(ILogger logger, JobId jobId, string jobName, JobState fromState, string node);

    [LoggerMessage(EventId = 2076, EventName = "JobCancellationRequested", Level = LogLevel.Information,
        Message = "The cancellation of job {JobId} (\"{JobName}\") was requested while node {LeaseOwner} runs attempt " +
            "{Attempt}. That node signals the handler's cancellation token within PollInterval; the job is cancelled when " +
            "the handler throws OperationCanceledException, and is never run again unless it succeeds or is dead-lettered.")]
    public static partial void JobCancellationRequested(ILogger logger, JobId jobId, string jobName, string? leaseOwner, int attempt);

    [LoggerMessage(EventId = 2077, EventName = "JobCancellationSignalled", Level = LogLevel.Information,
        Message = "The cancellation of job {JobId} (\"{JobName}\") was requested, so node {Node} signalled the cancellation " +
            "token of its handler at attempt {Attempt}.")]
    public static partial void JobCancellationSignalled(ILogger logger, JobId jobId, string jobName, int attempt, string node);

    [LoggerMessage(EventId = 2078, EventName = "RequestedCancellationDone", Level = LogLevel.Information,
        Message = "Job {JobId} (\"{JobName}\") was cancelled at attempt {Attempt} of {MaxAttempts}, as its cancellation was " +
            "requested and its run {Ending}. It does not run again.")]
    public static partial void RequestedCancellationDone(ILogger logger, JobId jobId, string jobName, int attempt, int maxAttempts, string ending);

    [LoggerMessage(EventId = 2079, EventName = "JobCancelledOnLeaseExpiry", Level = LogLevel.Warning,
        Message = "The lease of job {JobId} (\"{JobName}\") ended at attempt {Attempt} of {MaxAttempts} without a renewal, " +
            "by the store's clock, while its cancellation was requested, so the job is cancelled instead of being enqueued " +
            "again. If its run is still going, its writes are refused.")]
    public static partial void JobCancelledOnLeaseExpiry(ILogger logger, JobId jobId, string jobName, int attempt, int maxAttempts);

    [LoggerMessage(EventId = 2085, EventName = "CancellationCheckFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not read which of this node's jobs have a cancellation request (failed checks in a row: " +
            "{FailedPasses}); it tries again every {Interval}. Until a check succeeds, the handlers of those jobs are not " +
            "signalled. While the failures last, they are logged at Debug as CancellationCheckStillFailing, and here again " +
            "once a minute.")]
    public static partial void CancellationCheckFailed(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2086, EventName = "CancellationCheckStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not read which of this node's jobs have a cancellation request (failed checks in a row: {FailedPasses}); it tries again in {Interval}.")]
    public static partial void CancellationCheckStillFailing(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2087, EventName = "CancellationCheckRecovered", Level = LogLevel.Information,
        Message = "Bellhop reads this node's cancellation requests again, after {FailedPasses} failed checks in a row.")]
    public static partial void CancellationCheckRecovered(ILogger logger, int failedPasses);

    [LoggerMessage(EventId = 2088, EventName = "HandlerAbandonedAtShutdown", Level = LogLevel.Warning,
        Message = "The handler of job {JobId} (\"{JobName}\") was still running attempt {Attempt} when node {Node} shut down, " +
            "so the node abandoned it and {Outcome} the job. The handler keeps running in the process, outside the node's " +
            "concurrency limit, and whatever it returns or throws is ignored.")]
    public static partial void HandlerAbandonedAtShutdown(ILogger logger, JobId jobId, string jobName, int attempt, string node, string outcome);

    [LoggerMessage(EventId = 2089, EventName = "HandlerLostLease", Level = LogLevel.Warning,
        Message = "The handler of job {JobId} (\"{JobName}\") is still running attempt {Attempt} on node {Node}, but the " +
            "store refused to renew its lease: the lease ended and the job was taken back. The handler keeps running " +
            "outside the node's concurrency limit, which no longer counts it, and whatever it returns or throws is ignored.")]
    public static partial void HandlerLostLease(ILogger logger, JobId jobId, string jobName, int attempt, string node);

    [LoggerMessage(EventId = 2099, EventName = "DetachmentNotRecorded", Level = LogLevel.Warning,
        Message = "Bellhop could not record in attempt {Attempt} of job {JobId} that its handler keeps running without its " +
            "claim ({Detachment}). The handler is still logged here, and the job is unchanged.")]
    public static partial void DetachmentNotRecorded(ILogger logger, JobId jobId, int attempt, AttemptDetachment detachment, Exception exception);

    [LoggerMessage(EventId = 2003, EventName = "JobCancelFailed", Level = LogLevel.Error,
        Message = "Bellhop could not cancel job {JobId}. The failure is thrown to the caller. When the store failed or did " +
            "not answer, the job may still have been cancelled or its request recorded; calling again is safe.")]
    public static partial void JobCancelFailed(ILogger logger, JobId jobId, Exception exception);

    [LoggerMessage(EventId = 2100, EventName = "RecurringJobCreated", Level = LogLevel.Information,
        Message = "Bellhop stored the recurring job \"{RecurringJobName}\" from this node's code or configuration ({Schedule}); it next runs at {NextRunAt:O}, by the store's clock.")]
    public static partial void RecurringJobCreated(ILogger logger, string recurringJobName, string schedule, DateTimeOffset? nextRunAt);

    [LoggerMessage(EventId = 2101, EventName = "RecurringJobUpdated", Level = LogLevel.Information,
        Message = "Bellhop updated the recurring job \"{RecurringJobName}\" to this node's code or configuration ({Schedule}), because its " +
            "definition there changed; it stays {State}. Schedule changed: {ScheduleChanged}; it next runs at {NextRunAt:O}, by the store's clock.")]
    public static partial void RecurringJobUpdated(
        ILogger logger, string recurringJobName, string schedule, RecurringJobState state, bool scheduleChanged, DateTimeOffset? nextRunAt);

    [LoggerMessage(EventId = 2102, EventName = "RecurringJobReapplied", Level = LogLevel.Information,
        Message = "No running worker node runs the stored definition of the recurring job \"{RecurringJobName}\" any more, " +
            "so Bellhop updated it to this node's code or configuration ({Schedule}); it stays {State}. Schedule changed: {ScheduleChanged}; it " +
            "next runs at {NextRunAt:O}, by the store's clock.")]
    public static partial void RecurringJobReapplied(
        ILogger logger, string recurringJobName, string schedule, RecurringJobState state, bool scheduleChanged, DateTimeOffset? nextRunAt);

    [LoggerMessage(EventId = 2103, EventName = "RecurringJobOrphaned", Level = LogLevel.Warning,
        Message = "No running worker node declares the recurring job \"{RecurringJobName}\" any more, so it is orphaned: it " +
            "is kept but creates no occurrence, and any occurrence of it still waiting was skipped. It was " +
            "{StateBeforeOrphan}, and returns to that state when a worker node that declares it runs again. Set its " +
            "orphan policy to Delete to remove such a job instead.")]
    public static partial void RecurringJobOrphaned(ILogger logger, string recurringJobName, RecurringJobState stateBeforeOrphan);

    [LoggerMessage(EventId = 2104, EventName = "RecurringJobRemoved", Level = LogLevel.Warning,
        Message = "No running worker node declares the recurring job \"{RecurringJobName}\" any more, and its orphan policy " +
            "is Delete, so its definition was removed and any occurrence of it still waiting was skipped. A worker node " +
            "that declares it creates it again.")]
    public static partial void RecurringJobRemoved(ILogger logger, string recurringJobName);

    [LoggerMessage(EventId = 2105, EventName = "RecurringJobRestored", Level = LogLevel.Information,
        Message = "This node declares the orphaned recurring job \"{RecurringJobName}\", so it is {State} again, as before " +
            "it was orphaned. Its definition was updated to this node's code or configuration: {DefinitionChanged}. Instants that fell due " +
            "while it was orphaned are not caught up; it next runs at {NextRunAt:O}, by the store's clock.")]
    public static partial void RecurringJobRestored(
        ILogger logger, string recurringJobName, RecurringJobState state, bool definitionChanged, DateTimeOffset? nextRunAt);

    [LoggerMessage(EventId = 2106, EventName = "RecurringWriteLost", Level = LogLevel.Debug,
        Message = "The recurring job \"{RecurringJobName}\" changed after Bellhop read it, so its {Write} changed nothing; " +
            "Bellhop reads it again and decides anew.")]
    public static partial void RecurringWriteLost(ILogger logger, string recurringJobName, string write);

    [LoggerMessage(EventId = 2107, EventName = "RecurringReconciliationFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not keep the stored recurring jobs in line with what running worker nodes declare (failed " +
            "passes in a row: {FailedPasses}); it tries again in {Interval}. Until a pass succeeds, the scheduler does not " +
            "create, orphan, remove, restore or update the jobs whose schedule the failure names, or any job when the store " +
            "failed. While the failures last, they are logged at " +
            "Debug as RecurringReconciliationStillFailing, and here again once a minute.")]
    public static partial void RecurringReconciliationFailed(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2108, EventName = "RecurringReconciliationStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not keep the stored recurring jobs in line with what running worker nodes declare (failed passes in a row: {FailedPasses}); it tries again in {Interval}.")]
    public static partial void RecurringReconciliationStillFailing(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2109, EventName = "RecurringReconciliationRecovered", Level = LogLevel.Information,
        Message = "Bellhop keeps the stored recurring jobs in line with what running worker nodes declare again, after {FailedPasses} failed passes in a row.")]
    public static partial void RecurringReconciliationRecovered(ILogger logger, int failedPasses);

    [LoggerMessage(EventId = 2110, EventName = "RecurringJobAdded", Level = LogLevel.Information,
        Message = "An operator added the recurring job \"{RecurringJobName}\" ({Schedule}); it next runs at {NextRunAt:O}, by the store's clock.")]
    public static partial void RecurringJobAdded(ILogger logger, string recurringJobName, string schedule, DateTimeOffset? nextRunAt);

    [LoggerMessage(EventId = 2111, EventName = "RecurringJobEdited", Level = LogLevel.Information,
        Message = "An operator changed the definition of the {Origin} recurring job \"{RecurringJobName}\" ({Schedule}); it " +
            "stays {State}. Schedule changed: {ScheduleChanged}; it next runs at {NextRunAt:O}, by the store's clock.")]
    public static partial void RecurringJobEdited(
        ILogger logger, string recurringJobName, RecurringJobOrigin origin, string schedule, RecurringJobState state, bool scheduleChanged, DateTimeOffset? nextRunAt);

    [LoggerMessage(EventId = 2112, EventName = "RecurringJobRemovedByOperator", Level = LogLevel.Information,
        Message = "An operator removed the {Origin} recurring job \"{RecurringJobName}\", which was {State}; any occurrence of it still " +
            "waiting was skipped.")]
    public static partial void RecurringJobRemovedByOperator(ILogger logger, string recurringJobName, RecurringJobOrigin origin, RecurringJobState state);

    [LoggerMessage(EventId = 2113, EventName = "RecurringJobPaused", Level = LogLevel.Information,
        Message = "An operator paused the recurring job \"{RecurringJobName}\"; it creates no occurrence until it is " +
            "resumed, and any occurrence of it still waiting was skipped.")]
    public static partial void RecurringJobPaused(ILogger logger, string recurringJobName);

    [LoggerMessage(EventId = 2114, EventName = "RecurringJobResumed", Level = LogLevel.Information,
        Message = "An operator resumed the recurring job \"{RecurringJobName}\". Instants that fell due while it was paused " +
            "are not caught up; it next runs at {NextRunAt:O}, by the store's clock.")]
    public static partial void RecurringJobResumed(ILogger logger, string recurringJobName, DateTimeOffset? nextRunAt);

    [LoggerMessage(EventId = 2115, EventName = "RecurringJobUnchanged", Level = LogLevel.Debug,
        Message = "The recurring job \"{RecurringJobName}\" already is {State}; nothing changed.")]
    public static partial void RecurringJobUnchanged(ILogger logger, string recurringJobName, string state);

    [LoggerMessage(EventId = 2116, EventName = "RecurringManagementFailed", Level = LogLevel.Error,
        Message = "Bellhop could not {Action}. The failure is thrown to the caller. When the store failed or did not " +
            "answer, the change may still have been made; read the recurring jobs before calling again.")]
    public static partial void RecurringManagementFailed(ILogger logger, string action, Exception exception);

    [LoggerMessage(EventId = 2117, EventName = "RecurringOccurrenceStarted", Level = LogLevel.Information,
        Message = "Occurrence {OccurrenceId} of the recurring job \"{RecurringJobName}\", for {ScheduledFor:O}, started: " +
            "job {JobId} (\"{JobName}\") is enqueued.")]
    public static partial void RecurringOccurrenceStarted(
        ILogger logger, long occurrenceId, string recurringJobName, DateTimeOffset scheduledFor, JobId? jobId, string? jobName);

    [LoggerMessage(EventId = 2118, EventName = "RecurringOccurrenceWaiting", Level = LogLevel.Information,
        Message = "Occurrence {OccurrenceId} of the recurring job \"{RecurringJobName}\", for {ScheduledFor:O}, waits: an " +
            "earlier occurrence is waiting or has not finished, and the overlap policy is Queue. It starts once every " +
            "earlier occurrence has finished.")]
    public static partial void RecurringOccurrenceWaiting(ILogger logger, long occurrenceId, string recurringJobName, DateTimeOffset scheduledFor);

    [LoggerMessage(EventId = 2119, EventName = "RecurringOccurrenceSkipped", Level = LogLevel.Information,
        Message = "Occurrence {OccurrenceId} of the recurring job \"{RecurringJobName}\", for {ScheduledFor:O}, was skipped " +
            "({SkipReason}): an earlier occurrence is waiting or has not finished, so the overlap policy started nothing.")]
    public static partial void RecurringOccurrenceSkipped(
        ILogger logger, long occurrenceId, string recurringJobName, DateTimeOffset scheduledFor, RecurringOccurrenceSkipReason? skipReason);

    [LoggerMessage(EventId = 2120, EventName = "RecurringJobSuperseded", Level = LogLevel.Warning,
        Message = "Job {JobId} (\"{JobName}\"), an earlier occurrence's job of the recurring job \"{RecurringJobName}\", was " +
            "unroutable and was cancelled as superseded when occurrence {OccurrenceId} started, so only the newer job runs " +
            "once a worker with its handler is running. The earlier run is lost; trigger the recurring job again to run it.")]
    public static partial void RecurringJobSuperseded(ILogger logger, JobId jobId, string jobName, string recurringJobName, long occurrenceId);

    [LoggerMessage(EventId = 2121, EventName = "RecurringPreviousCancelled", Level = LogLevel.Information,
        Message = "Job {JobId} (\"{JobName}\"), an earlier occurrence's job of the recurring job \"{RecurringJobName}\", was " +
            "cancelled from {FromState} because occurrence {OccurrenceId} started under the overlap policy CancelPrevious.")]
    public static partial void RecurringPreviousCancelled(
        ILogger logger, JobId jobId, string jobName, JobState fromState, string recurringJobName, long occurrenceId);

    [LoggerMessage(EventId = 2122, EventName = "RecurringPreviousCancellationRequested", Level = LogLevel.Information,
        Message = "The cancellation of job {JobId} (\"{JobName}\"), an earlier occurrence's job of the recurring job " +
            "\"{RecurringJobName}\" that node {LeaseOwner} is running, was requested because occurrence {OccurrenceId} started " +
            "under the overlap policy CancelPrevious. Both run until its handler honours its cancellation token.")]
    public static partial void RecurringPreviousCancellationRequested(
        ILogger logger, JobId jobId, string jobName, string? leaseOwner, string recurringJobName, long occurrenceId);

    [LoggerMessage(EventId = 2123, EventName = "WaitingOccurrencesStartFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not start the recurring jobs' waiting occurrences whose turn has come (failed passes in a " +
            "row: {FailedPasses}); it tries again in {Interval}. Until a pass succeeds, those occurrences keep waiting. While " +
            "the failures last, they are logged at Debug as WaitingOccurrencesStillFailing, and here again once a minute.")]
    public static partial void WaitingOccurrencesStartFailed(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2124, EventName = "WaitingOccurrencesStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not start the recurring jobs' waiting occurrences (failed passes in a row: {FailedPasses}); it tries again in {Interval}.")]
    public static partial void WaitingOccurrencesStillFailing(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2125, EventName = "WaitingOccurrencesRecovered", Level = LogLevel.Information,
        Message = "Bellhop starts the recurring jobs' waiting occurrences again, after {FailedPasses} failed passes in a row.")]
    public static partial void WaitingOccurrencesRecovered(ILogger logger, int failedPasses);

    [LoggerMessage(EventId = 2127, EventName = "RecurringMissCaughtUp", Level = LogLevel.Warning,
        Message = "{MissedCount} due instants of the recurring job \"{RecurringJobName}\", from {FirstMissed:O} to {LastMissed:O}, " +
            "were missed: its trigger ran {LateBy} after the last of them, more than MisfireThreshold ({MisfireThreshold}). " +
            "Its misfire policy RunOnce caught them up with one occurrence, {OccurrenceId} for {ScheduledFor:O}, which the overlap " +
            "policy left {OccurrenceState}. It next runs at {NextRunAt:O}, by the store's clock.")]
    public static partial void RecurringMissCaughtUp(
        ILogger logger,
        long missedCount,
        string recurringJobName,
        DateTimeOffset firstMissed,
        DateTimeOffset lastMissed,
        TimeSpan lateBy,
        TimeSpan misfireThreshold,
        long? occurrenceId,
        DateTimeOffset scheduledFor,
        RecurringOccurrenceState? occurrenceState,
        DateTimeOffset? nextRunAt);

    [LoggerMessage(EventId = 2128, EventName = "RecurringMissDropped", Level = LogLevel.Warning,
        Message = "{MissedCount} due instants of the recurring job \"{RecurringJobName}\", from {FirstMissed:O} to {LastMissed:O}, " +
            "were missed: its trigger ran {LateBy} after the last of them, more than MisfireThreshold ({MisfireThreshold}). " +
            "Its misfire policy Skip dropped them with no occurrence; {OnTimeCount} on-time instants got theirs. It next runs at " +
            "{NextRunAt:O}, by the store's clock.")]
    public static partial void RecurringMissDropped(
        ILogger logger,
        long missedCount,
        string recurringJobName,
        DateTimeOffset firstMissed,
        DateTimeOffset lastMissed,
        TimeSpan lateBy,
        TimeSpan misfireThreshold,
        int onTimeCount,
        DateTimeOffset? nextRunAt);

    [LoggerMessage(EventId = 2129, EventName = "RecurringMissRunAll", Level = LogLevel.Warning,
        Message = "{MissedCount} due instants of the recurring job \"{RecurringJobName}\", from {FirstMissed:O} to {LastMissed:O}, " +
            "were missed: its trigger ran {LateBy} after the last of them, more than MisfireThreshold ({MisfireThreshold}). " +
            "Its misfire policy RunAll created one occurrence for each, {CreatedCount} in all with the on-time ones, for the instants " +
            "from {FirstCreated:O} to {LastCreated:O}, and dropped none. It next runs at {NextRunAt:O}, by the store's clock.")]
    public static partial void RecurringMissRunAll(
        ILogger logger,
        long missedCount,
        string recurringJobName,
        DateTimeOffset firstMissed,
        DateTimeOffset lastMissed,
        TimeSpan lateBy,
        TimeSpan misfireThreshold,
        int createdCount,
        DateTimeOffset firstCreated,
        DateTimeOffset lastCreated,
        DateTimeOffset? nextRunAt);

    [LoggerMessage(EventId = 2130, EventName = "RecurringMissRunAllDropped", Level = LogLevel.Warning,
        Message = "{MissedCount} due instants of the recurring job \"{RecurringJobName}\", from {FirstMissed:O} to {LastMissed:O}, " +
            "were missed: its trigger ran {LateBy} after the last of them, more than MisfireThreshold ({MisfireThreshold}). " +
            "Its misfire policy RunAll keeps at most {MaxRunAllOccurrences} with the on-time ones, which always run, so it created " +
            "{CreatedCount} occurrences, for the most recent instants from {FirstCreated:O} to {LastCreated:O}, and dropped the " +
            "{DroppedCount} older ones, from {FirstDropped:O} to {LastDropped:O}. It next runs at {NextRunAt:O}, by the store's clock.")]
    public static partial void RecurringMissRunAllDropped(
        ILogger logger,
        long missedCount,
        string recurringJobName,
        DateTimeOffset firstMissed,
        DateTimeOffset lastMissed,
        TimeSpan lateBy,
        TimeSpan misfireThreshold,
        int maxRunAllOccurrences,
        int createdCount,
        DateTimeOffset firstCreated,
        DateTimeOffset lastCreated,
        long droppedCount,
        DateTimeOffset firstDropped,
        DateTimeOffset lastDropped,
        DateTimeOffset? nextRunAt);

    [LoggerMessage(EventId = 2131, EventName = "RecurringMissPassedOver", Level = LogLevel.Warning,
        Message = "{MissedCount} due instants of the recurring job \"{RecurringJobName}\", from {FirstMissed:O} to {LastMissed:O}, " +
            "had fallen due with no trigger run for them yet when its {Write} passed over them, so they are missed and got no " +
            "occurrence ({DroppedBy}). When the entry has an exception, this node could not evaluate the job's schedule, so " +
            "only the first overdue instant is counted.")]
    public static partial void RecurringMissPassedOver(
        ILogger logger,
        long missedCount,
        string recurringJobName,
        DateTimeOffset firstMissed,
        DateTimeOffset lastMissed,
        string write,
        RecurringMissDropReason droppedBy,
        Exception? exception);

    [LoggerMessage(EventId = 2132, EventName = "RecurringTriggerFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not trigger the recurring jobs that are due (failed passes in a row: {FailedPasses}); it " +
            "tries again in {Interval}. Each due job is tried apart, so one that fails holds back no other. A trigger whose " +
            "write the store failed changed neither the job's next run nor any occurrence; one whose answer was lost, or broke " +
            "the store's contract, may have landed, and the next pass then finds the job's next run moved. " +
            "Until a pass succeeds, no occurrence is created on schedule, and the instants that pass meanwhile are judged by " +
            "MisfireThreshold when one does. While the failures last, they are logged at Debug as RecurringTriggerStillFailing, " +
            "and here again once a minute.")]
    public static partial void RecurringTriggerFailed(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2133, EventName = "RecurringTriggerStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not trigger the recurring jobs that are due (failed passes in a row: {FailedPasses}); it tries again in {Interval}.")]
    public static partial void RecurringTriggerStillFailing(ILogger logger, int failedPasses, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2134, EventName = "RecurringTriggerRecovered", Level = LogLevel.Information,
        Message = "Bellhop triggers the recurring jobs that are due again, after {FailedPasses} failed passes in a row.")]
    public static partial void RecurringTriggerRecovered(ILogger logger, int failedPasses);

    [LoggerMessage(EventId = 2135, EventName = "RecurringEventObserverFailed", Level = LogLevel.Error,
        Message = "The job events observer {Observer} threw from {Event} for the recurring job \"{RecurringJobName}\". The " +
            "recurring job and its record of the miss are unchanged, and the other observers are still called.")]
    public static partial void RecurringEventObserverFailed(ILogger logger, string recurringJobName, string @event, string observer, Exception exception);

    [LoggerMessage(EventId = 2136, EventName = "RecurringEventObserversUnresolved", Level = LogLevel.Error,
        Message = "Bellhop could not resolve the job events observers for {Event} of the recurring job \"{RecurringJobName}\", " +
            "so none was called for it. The recurring job and its record of the miss are unchanged.")]
    public static partial void RecurringEventObserversUnresolved(ILogger logger, string recurringJobName, string @event, Exception exception);

    [LoggerMessage(EventId = 2137, EventName = "RecurringEventScopeDisposalFailed", Level = LogLevel.Error,
        Message = "A service of the job events observers threw while the scope of {Event} for the recurring job " +
            "\"{RecurringJobName}\" was disposed. The recurring job and its record of the miss are unchanged.")]
    public static partial void RecurringEventScopeDisposalFailed(ILogger logger, string recurringJobName, string @event, Exception exception);

    [LoggerMessage(EventId = 2138, EventName = "RecurringTriggerSkipped", Level = LogLevel.Warning,
        Message = "The recurring job \"{RecurringJobName}\" is due, but this node cannot trigger it, so it left the job as it " +
            "is for a node that can; logged again once a minute while it lasts. {Reason}")]
    public static partial void RecurringTriggerSkipped(ILogger logger, string recurringJobName, string reason, Exception exception);

    [LoggerMessage(EventId = 2139, EventName = "RecurringMissesRemoved", Level = LogLevel.Information,
        Message = "Retention cleanup on this node removed {Removed} records of missed recurring instants, recorded longer " +
            "than RetentionDeadLettered ({Retention}) ago.")]
    public static partial void RecurringMissesRemoved(ILogger logger, int removed, TimeSpan retention);

    [LoggerMessage(EventId = 2140, EventName = "RetentionDeadLetterRemoved", Level = LogLevel.Information,
        Message = "Dead-lettered job {JobId} (\"{JobName}\") was removed by retention cleanup on node {Node}, with its history, " +
            "parameters, captured logs and tags: it had been dead-lettered for longer than RetentionDeadLettered ({Retention}).")]
    public static partial void RetentionDeadLetterRemoved(ILogger logger, JobId jobId, string jobName, string node, TimeSpan retention);

    [LoggerMessage(EventId = 2141, EventName = "RetentionJobRemoved", Level = LogLevel.Debug,
        Message = "Job {JobId} (\"{JobName}\") was removed by retention cleanup on node {Node}, with its history, parameters, " +
            "captured logs and tags: it had been {State} for longer than its retention ({Retention}).")]
    public static partial void RetentionJobRemoved(ILogger logger, JobId jobId, string jobName, JobState state, string node, TimeSpan retention);

    [LoggerMessage(EventId = 2142, EventName = "RetentionCleanupRan", Level = LogLevel.Information,
        Message = "Retention cleanup on this node removed {Succeeded} succeeded, {Cancelled} cancelled and {DeadLettered} " +
            "dead-lettered jobs past their retention, in {Batches} batches.")]
    public static partial void RetentionCleanupRan(ILogger logger, int succeeded, int cancelled, int deadLettered, int batches);

    [LoggerMessage(EventId = 2143, EventName = "RetentionCleanupFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not remove the finished jobs, or the records of missed recurring instants, past their " +
            "retention (failed runs in a row: {FailedRuns}); it tries again in {Interval}. This run removed {Removed} jobs " +
            "before the failure, each logged; the others stay stored until a run succeeds. A batch whose answer was lost may " +
            "still have removed jobs, which are then not logged.")]
    public static partial void RetentionCleanupFailed(ILogger logger, int failedRuns, TimeSpan interval, int removed, Exception exception);

    [LoggerMessage(EventId = 2144, EventName = "RetentionCleanupRecovered", Level = LogLevel.Information,
        Message = "Bellhop removes the finished jobs past their retention again, after {FailedRuns} failed runs in a row.")]
    public static partial void RetentionCleanupRecovered(ILogger logger, int failedRuns);

    [LoggerMessage(EventId = 2126, EventName = "WaitingOccurrenceDropped", Level = LogLevel.Information,
        Message = "Occurrence {OccurrenceId} of the recurring job \"{RecurringJobName}\", for {ScheduledFor:O}, was waiting " +
            "and was skipped instead of starting: its recurring job is no longer stored, as the trigger that created it " +
            "landed just after the job was removed.")]
    public static partial void WaitingOccurrenceDropped(ILogger logger, long occurrenceId, string recurringJobName, DateTimeOffset scheduledFor);

    [LoggerMessage(EventId = 2150, EventName = "InlineJobNotClaimed", Level = LogLevel.Warning,
        Message = "Job {JobId} (\"{JobName}\") in queue \"{Queue}\" was stored enqueued, but Inline execution could not claim " +
            "it to run it in the call that created it: {Reason}. The call throws once its other work is done; the job stays " +
            "as the store has it.")]
    public static partial void InlineJobNotClaimed(ILogger logger, JobId jobId, string jobName, string queue, string reason);

    [LoggerMessage(EventId = 2151, EventName = "InlineOutcomeNotWritten", Level = LogLevel.Error,
        Message = "Job {JobId} (\"{JobName}\") ran in the caller's call, but Bellhop could not write how its attempt ended, " +
            "so the call throws. The job stays processing under this node's lease until the lease ends.")]
    public static partial void InlineOutcomeNotWritten(ILogger logger, JobId jobId, string jobName, Exception exception);

    [LoggerMessage(EventId = 2160, EventName = "TelemetryListenerFailed", Level = LogLevel.Warning,
        Message = "A listener of Bellhop's activity source or meter threw while Bellhop recorded {Instrument}; the span or " +
            "measurement was dropped and the job went on. Later failures are logged at Debug as TelemetryListenerStillFailing.")]
    public static partial void TelemetryListenerFailed(ILogger logger, string instrument, Exception exception);

    [LoggerMessage(EventId = 2161, EventName = "TelemetryListenerStillFailing", Level = LogLevel.Debug,
        Message = "A listener of Bellhop's activity source or meter threw again while Bellhop recorded {Instrument}; the span or measurement was dropped.")]
    public static partial void TelemetryListenerStillFailing(ILogger logger, string instrument, Exception exception);

    [LoggerMessage(EventId = 2170, EventName = "WorkWaitFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not wait for the store's news of new work; it claims again after {Interval}, as it would " +
            "without notifications. Enqueued jobs are still claimed, at most one PollInterval later than with them. While " +
            "the failures last, they are logged at Debug as WorkWaitStillFailing.")]
    public static partial void WorkWaitFailed(ILogger logger, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2171, EventName = "WorkWaitStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop still could not wait for the store's news of new work; it claims again after {Interval}.")]
    public static partial void WorkWaitStillFailing(ILogger logger, TimeSpan interval, Exception exception);

    [LoggerMessage(EventId = 2172, EventName = "RecurringConfigurationApplied", Level = LogLevel.Information,
        Message = "Bellhop applied the changed recurring jobs of configuration section Bellhop:RecurringJobs without a restart. " +
            "Added: {Added}; changed: {Changed}; removed: {Removed}. A removed job is orphaned or deleted, by its orphan policy, " +
            "once no running worker node declares it.")]
    public static partial void RecurringConfigurationApplied(ILogger logger, string added, string changed, string removed);

    [LoggerMessage(EventId = 2173, EventName = "RecurringConfigurationRefused", Level = LogLevel.Warning,
        Message = "Bellhop did not apply the changed recurring jobs of configuration section Bellhop:RecurringJobs, and keeps " +
            "every one it declared before, unchanged. It tries again at each scheduler pass, and logs again only when the " +
            "problems change: {Problems}")]
    public static partial void RecurringConfigurationRefused(ILogger logger, string problems);

    [LoggerMessage(EventId = 2174, EventName = "RecurringDeclarationNotApplied", Level = LogLevel.Warning,
        Message = "This node declares the recurring job \"{RecurringJobName}\" in {Origin}, but the store has a recurring job " +
            "of that name with origin {StoredOrigin}, so this node leaves it as it is. To move the job to {Origin}, remove its " +
            "declaration from {StoredOrigin}; once the stored job is orphaned, remove it, and a node that declares it in {Origin} creates it again.")]
    public static partial void RecurringDeclarationNotApplied(
        ILogger logger, string recurringJobName, RecurringJobOrigin origin, RecurringJobOrigin storedOrigin);

    [LoggerMessage(EventId = 2190, EventName = "ContinuationEnqueued", Level = LogLevel.Debug,
        Message = "Continuation {JobId} (\"{JobName}\") of job {ParentId} was enqueued, as its parent's outcome released it.")]
    public static partial void ContinuationEnqueued(ILogger logger, JobId jobId, string jobName, JobId? parentId);

    [LoggerMessage(EventId = 2191, EventName = "ContinuationCancelled", Level = LogLevel.Information,
        Message = "Continuation {JobId} (\"{JobName}\") of job {ParentId} was cancelled with its parent's outcome, and its " +
            "history records why: its parent succeeded and its condition is OnFailure, or its parent, or a job further up " +
            "the chain, was cancelled, deleted or removed by retention. It does not run, and requeuing the parent does not bring it back.")]
    public static partial void ContinuationCancelled(ILogger logger, JobId jobId, string jobName, JobId? parentId);

    [LoggerMessage(EventId = 2192, EventName = "ContinuationAdded", Level = LogLevel.Debug,
        Message = "Continuation {JobId} (\"{JobName}\") was added to job {ParentId} with condition {Condition}, and stored {State}.")]
    public static partial void ContinuationAdded(
        ILogger logger, JobId jobId, string jobName, JobId parentId, ContinuationCondition condition, JobState state);

    [LoggerMessage(EventId = 2193, EventName = "ChainCreated", Level = LogLevel.Debug,
        Message = "A chain of {StepCount} steps was stored, {CreatedCount} of them new jobs, starting with job {FirstJobId}.")]
    public static partial void ChainCreated(ILogger logger, int stepCount, int createdCount, JobId firstJobId);

    [LoggerMessage(EventId = 2200, EventName = "JobsCreationFailed", Level = LogLevel.Error,
        Message = "Bellhop could not create the {Count} jobs of a bulk enqueue. The failure is thrown to the caller. When the " +
            "store failed or did not answer, the jobs may still have been stored, all of them and never only some, and calling " +
            "again can create them twice unless they have unique keys.")]
    public static partial void JobsCreationFailed(ILogger logger, int count, Exception exception);

    [LoggerMessage(EventId = 2201, EventName = "JobResultDroppedForSize", Level = LogLevel.Warning,
        Message = "Job {JobId} (\"{JobName}\") succeeded, but its result of {Size} bytes is larger than the result size limit of " +
            "{Limit} bytes, so it was not stored. Return a smaller result, such as a reference to data kept elsewhere, or raise " +
            "ResultSizeLimit.")]
    public static partial void JobResultDroppedForSize(ILogger logger, JobId jobId, string jobName, long size, long limit);

    [LoggerMessage(EventId = 2202, EventName = "JobResultNotSerialized", Level = LogLevel.Warning,
        Message = "The serializer could not write the result of job {JobId} (\"{JobName}\"), so no result is stored: {Failure}. " +
            "The job still succeeds: its work was done, and running it again would do it twice.")]
    public static partial void JobResultNotSerialized(ILogger logger, JobId jobId, string jobName, string failure);

    [LoggerMessage(EventId = 2210, EventName = "ConcurrencyKeyMaxSet", Level = LogLevel.Information,
        Message = "Concurrency key \"{Key}\" now has Max {Max}: at most that many of its jobs process at once across all " +
            "nodes. Jobs already running keep running.")]
    public static partial void ConcurrencyKeyMaxSet(ILogger logger, string key, string max);

    [LoggerMessage(EventId = 2211, EventName = "RateLimitSet", Level = LogLevel.Information,
        Message = "Rate-limit key \"{Key}\" now has the rate limit {RateLimit} across all nodes. Jobs already running keep running.")]
    public static partial void RateLimitSet(ILogger logger, string key, string rateLimit);

    [LoggerMessage(EventId = 2212, EventName = "ThrottleUnchanged", Level = LogLevel.Debug,
        Message = "Throttle key \"{Key}\" already had {Setting}; nothing changed.")]
    public static partial void ThrottleUnchanged(ILogger logger, string key, string setting);

    [LoggerMessage(EventId = 2213, EventName = "ThrottleChangeFailed", Level = LogLevel.Error,
        Message = "Bellhop could not {Action}. The failure is thrown to the caller. When the store failed or did not " +
            "answer, the change may still have been made; calling again is safe.")]
    public static partial void ThrottleChangeFailed(ILogger logger, string action, Exception exception);

    [LoggerMessage(EventId = 2220, EventName = "JobCreatedInTransaction", Level = LogLevel.Debug,
        Message = "Job {JobId} (\"{JobName}\") was created in queue \"{Queue}\" inside the application's database transaction; " +
            "it exists only once that transaction commits, and no OnEnqueued event is raised for it.")]
    public static partial void JobCreatedInTransaction(ILogger logger, JobId jobId, string jobName, string queue);

    [LoggerMessage(EventId = 2230, EventName = "BatchCreated", Level = LogLevel.Debug,
        Message = "Batch {BatchId} (\"{BatchName}\") was stored {State} with {CreatedCount} of its {MemberCount} member jobs " +
            "created new and {ContinuationCount} batch continuations.")]
    public static partial void BatchCreated(
        ILogger logger, string batchId, string batchName, int createdCount, int memberCount, int continuationCount, BatchState state);

    [LoggerMessage(EventId = 2231, EventName = "BatchStateChanged", Level = LogLevel.Information,
        Message = "Batch {BatchId} (\"{BatchName}\") is now {State}: every member it was created with has finished, and it is " +
            "Succeeded when every one succeeded, Completed otherwise. The batch continuations this releases were enqueued.")]
    public static partial void BatchStateChanged(ILogger logger, string batchId, string batchName, BatchState state);

    [LoggerMessage(EventId = 2232, EventName = "BatchContinuationEnqueued", Level = LogLevel.Debug,
        Message = "Batch continuation {JobId} (\"{JobName}\") of batch {BatchId} was enqueued, as its batch's outcome released it.")]
    public static partial void BatchContinuationEnqueued(ILogger logger, JobId jobId, string jobName, string batchId);

    [LoggerMessage(EventId = 2233, EventName = "BatchContinuationCancelled", Level = LogLevel.Information,
        Message = "Batch continuation {JobId} (\"{JobName}\") of batch {BatchId} was cancelled because retention removed its " +
            "batch while it still awaited it. It does not run.")]
    public static partial void BatchContinuationCancelled(ILogger logger, JobId jobId, string jobName, string batchId);

    [LoggerMessage(EventId = 2234, EventName = "BatchRemoved", Level = LogLevel.Information,
        Message = "Batch {BatchId} (\"{BatchName}\"), {State}, was removed by retention cleanup on node {Node} with its " +
            "{MemberCount} stored members, each past its state's retention.")]
    public static partial void BatchRemoved(ILogger logger, string batchId, string batchName, BatchState state, int memberCount, string node);

    [LoggerMessage(EventId = 2235, EventName = "BatchReadFailed", Level = LogLevel.Error,
        Message = "Bellhop could not read batch {BatchId} from the store. The failure is thrown to the caller.")]
    public static partial void BatchReadFailed(ILogger logger, string batchId, Exception exception);

    [LoggerMessage(EventId = 2240, EventName = "OutboundRequestRefused", Level = LogLevel.Warning,
        Message = "Job {JobId} (\"{JobName}\") was refused its outbound request to host {Host} by the {Rule} rule before it was " +
            "sent, and the job is dead-lettered without a retry.")]
    public static partial void OutboundRequestRefused(ILogger logger, JobId jobId, string jobName, OutboundRule rule, string host);

    [LoggerMessage(EventId = 2250, EventName = "InlineJobDeferred", Level = LogLevel.Information,
        Message = "Job {JobId} (\"{JobName}\") is enqueued, but its concurrency key \"{ConcurrencyKey}\" is held by as many " +
            "processing jobs as its Max, so Inline execution deferred it: the call goes on without it, and the call of the next " +
            "inline run with the key to end in this process runs it. While no inline run in this process holds the key, it " +
            "waits for a worker or the test harness's drain.")]
    public static partial void InlineJobDeferred(ILogger logger, JobId jobId, string jobName, string concurrencyKey);

    [LoggerMessage(EventId = 2251, EventName = "InlineJobRateLimited", Level = LogLevel.Information,
        Message = "Job {JobId} (\"{JobName}\") is enqueued, but its rate limit is reached in the current window, so Inline " +
            "execution did not run it: the call goes on without it, and it stays enqueued for a worker or the test harness's " +
            "drain to run once the window allows.")]
    public static partial void InlineJobRateLimited(ILogger logger, JobId jobId, string jobName);

    [LoggerMessage(EventId = 2252, EventName = "InlineReleasedJobNotClaimed", Level = LogLevel.Warning,
        Message = "Job {JobId} (\"{JobName}\") in queue \"{Queue}\" was enqueued by another job's outcome, or deferred " +
            "behind its concurrency key, but Inline execution could not claim it to run it in this call: the maintenance " +
            "pause is on, the queue is paused or at its concurrency limit, or the store pauses claims, as a Redis store does " +
            "while it reconciles after a reset or until a worker node has initialised it. It stays enqueued for a worker or " +
            "the test harness's drain, as it would wait in production.")]
    public static partial void InlineReleasedJobNotClaimed(ILogger logger, JobId jobId, string jobName, string queue);

    [LoggerMessage(EventId = 2253, EventName = "InlineRunsTooDeep", Level = LogLevel.Warning,
        Message = "Inline execution did not run the jobs a call stored ({Count}), starting with job {JobId} (\"{JobName}\"): the " +
            "call is nested in {Depth} inline runs, the most it allows. The jobs stay enqueued and the call throws. Work that " +
            "enqueues itself recursively can schedule its next job instead, and a test can run it with the test harness's " +
            "RunPendingAsync.")]
    public static partial void InlineRunsTooDeep(ILogger logger, int count, JobId jobId, string jobName, int depth);

    [LoggerMessage(EventId = 2280, EventName = "CorrelationIdSourceRejected", Level = LogLevel.Warning,
        Message = "The correlation id from the {Source} was not used, as it is not a valid correlation id: {Problem} The job " +
            "takes its correlation id from the next source. The value is not logged, as it may be a client's text.")]
    public static partial void CorrelationIdSourceRejected(ILogger logger, string source, string problem);

    [LoggerMessage(EventId = 2290, EventName = "ProgressWriteFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not store a progress report of job {JobId}, so the report is dropped; the handler goes on, " +
            "and its next report is written as usual. Later failures of the same run are logged at Debug as " +
            "ProgressWriteStillFailing.")]
    public static partial void ProgressWriteFailed(ILogger logger, JobId jobId, Exception exception);

    [LoggerMessage(EventId = 2291, EventName = "ProgressWriteStillFailing", Level = LogLevel.Debug,
        Message = "Bellhop again could not store a progress report of job {JobId}, so the report is dropped.")]
    public static partial void ProgressWriteStillFailing(ILogger logger, JobId jobId, Exception exception);

    [LoggerMessage(EventId = 2292, EventName = "CapturedLogTruncated", Level = LogLevel.Information,
        Message = "The captured log of job {JobId} is full: it reached CapturedLogLimit ({Limit} bytes), at this attempt " +
            "({Attempt}) or an earlier one, so the attempt's later lines are not kept; they still reach every other logging " +
            "provider. Each attempt that finds the log full logs this once.")]
    public static partial void CapturedLogTruncated(ILogger logger, JobId jobId, long limit, int attempt);

    [LoggerMessage(EventId = 2293, EventName = "CapturedLogWriteFailed", Level = LogLevel.Warning,
        Message = "Bellhop could not store captured log lines of job {JobId}, so the run's later lines are not kept, and the " +
            "log is marked where it was cut, if the store can still be written.")]
    public static partial void CapturedLogWriteFailed(ILogger logger, JobId jobId, Exception exception);
}
