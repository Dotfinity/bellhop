using Bellhop.Jobs;
using Microsoft.Extensions.Logging;

namespace Bellhop.Redis;

/// <summary>The log events of the Redis store and of Redis notifications. The event ids are stable: operators filter and alert on them.</summary>
internal static partial class RedisLog
{
    [LoggerMessage(EventId = 4300, EventName = "LayoutMigrationLockWaiting", Level = LogLevel.Information,
        Message = "Another node holds the migration lock of the Bellhop keys under the prefix \"{KeyPrefix}\", so it is " +
            "migrating the key layout. This node waits for the lock, then reads the layout version again and applies only " +
            "what is still missing.")]
    public static partial void LayoutMigrationLockWaiting(ILogger logger, string keyPrefix);

    [LoggerMessage(EventId = 4301, EventName = "LayoutMigrationLockNotReleased", Level = LogLevel.Warning,
        Message = "This node could not release the migration lock of the Bellhop keys under the prefix \"{KeyPrefix}\" " +
            "after it tried to migrate the key layout. The lock expires within 30 seconds; until then, other nodes that " +
            "start wait for it.")]
    public static partial void LayoutMigrationLockNotReleased(ILogger logger, string keyPrefix, Exception exception);

    [LoggerMessage(EventId = 4302, EventName = "WakeupsLost", Level = LogLevel.Warning,
        Message = "The connection on which this node receives Redis wake-ups failed ({FailureType}). Until it " +
            "returns, the node finds new work only by polling; the client connects again and subscribes again by itself.")]
    public static partial void WakeupsLost(ILogger logger, string failureType, Exception? exception);

    [LoggerMessage(EventId = 4303, EventName = "WakeupsRestored", Level = LogLevel.Information,
        Message = "The connection on which this node receives Redis wake-ups is back, and its subscriptions with " +
            "it. The node claims once at once, for work that arrived while it was lost.")]
    public static partial void WakeupsRestored(ILogger logger);

    [LoggerMessage(EventId = 4304, EventName = "WakeupsNotSubscribed", Level = LogLevel.Warning,
        Message = "This node could not subscribe to the Redis wake-up channels. It finds new work by polling, and " +
            "tries to subscribe again when it next waits for work, or, for a queue's channel, when it next claims from the " +
            "queue. It logs this again only after a subscription has succeeded.")]
    public static partial void WakeupsNotSubscribed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4305, EventName = "WakeupsNotUnsubscribed", Level = LogLevel.Warning,
        Message = "This node could not send the UNSUBSCRIBE of a Redis wake-up channel, after a failed subscription or as " +
            "it was disposed. The subscription ends with the multiplexer's subscription connection; until then, its messages are ignored.")]
    public static partial void WakeupsNotUnsubscribed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4306, EventName = "ServerDetected", Level = LogLevel.Information,
        Message = "The Redis store is connected to {Server}, which it identified with HELLO and INFO, and which runs the " +
            "trivial script it probes scripting with. Calls go through from now on; the store checks the server again " +
            "after every lost connection or change of roles.")]
    public static partial void ServerDetected(ILogger logger, string server);

    [LoggerMessage(EventId = 4307, EventName = "ServerFamilyNotRecognised", Level = LogLevel.Warning,
        Message = "The Redis store is connected to a server it does not recognise: it calls itself {ServerName}, version " +
            "{ServerVersion}, and is none of Redis, Valkey, Garnet, Dragonfly, Kvrocks, KeyDB and Redict. The store works " +
            "on it, as it runs scripts, but Bellhop is not tested on it and applies no family's adjustments.")]
    public static partial void ServerFamilyNotRecognised(ILogger logger, string serverName, string serverVersion);

    [LoggerMessage(EventId = 4308, EventName = "PersistenceWithoutAof", Level = LogLevel.Warning,
        Message = "The Redis server {Server} writes no append-only file (AOF): it persists by snapshot only, or not at " +
            "all, so acknowledged jobs can be lost in a crash. {Advice}")]
    public static partial void PersistenceWithoutAof(ILogger logger, string server, string advice);

    [LoggerMessage(EventId = 4309, EventName = "PersistenceUnknown", Level = LogLevel.Warning,
        Message = "The Redis store could not read whether the server {Server} writes an append-only file (AOF): INFO has " +
            "no aof_enabled, and CONFIG GET appendonly gave no answer. If it persists by snapshot only, or not at all, " +
            "acknowledged jobs can be lost in a crash. {Advice}")]
    public static partial void PersistenceUnknown(ILogger logger, string server, string advice);

    [LoggerMessage(EventId = 4310, EventName = "ReplicationAsynchronous", Level = LogLevel.Information,
        Message = "The Redis server {Server} has connected replicas: {Replicas}. Replication is asynchronous, so a failover " +
            "to a replica can drop writes the primary had acknowledged, jobs among them.")]
    public static partial void ReplicationAsynchronous(ILogger logger, string server, int replicas);

    [LoggerMessage(EventId = 4311, EventName = "ServerMayEvict", Level = LogLevel.Error,
        Message = "The Redis server {Server}, which this running node is now connected to, has maxmemory-policy " +
            "{Policy}: it may evict job data when it reaches maxmemory, and resets caused by eviction are not detected. " +
            "The node keeps running; a starting node refuses such a server. Set maxmemory-policy to noeviction.")]
    public static partial void ServerMayEvict(ILogger logger, string server, string policy);

    [LoggerMessage(EventId = 4312, EventName = "EvictionPolicyUnknown", Level = LogLevel.Warning,
        Message = "The Redis store could not read the maxmemory-policy of the server {Server}: INFO has no " +
            "maxmemory_policy, and CONFIG GET maxmemory-policy gave no answer, as a server that restricts CONFIG or a " +
            "multiplexer without allowAdmin refuses it. Under any policy but noeviction the server may evict job data, " +
            "and resets caused by eviction are not detected: make sure the policy is noeviction.")]
    public static partial void EvictionPolicyUnknown(ILogger logger, string server);

    [LoggerMessage(EventId = 4313, EventName = "ScriptingUnavailable", Level = LogLevel.Error,
        Message = "The Redis server {Server}, which this running node is now connected to, refused the trivial script " +
            "the store probes scripting with: {Error}. The store makes every change with a script, so every store call " +
            "fails until a server that runs scripts is back; each call checks the server again. {Advice}")]
    public static partial void ScriptingUnavailable(ILogger logger, string server, string error, string advice);

    [LoggerMessage(EventId = 4314, EventName = "ServerNotIdentified", Level = LogLevel.Warning,
        Message = "The Redis store could not identify the server it is connected to: neither HELLO nor INFO gave its name " +
            "or version. The store works on it, as it runs scripts, but Bellhop cannot tell which server it is, is not " +
            "tested on it and applies no family's adjustments.")]
    public static partial void ServerNotIdentified(ILogger logger);

    [LoggerMessage(EventId = 4315, EventName = "StoreWasReset", Level = LogLevel.Error,
        Message = "The Redis store lost or rolled back its data in the namespace {Namespace}: its generation marker was " +
            "missing, or older than the value {LastSeen} this node had seen, as after FLUSHALL, a restore from an older " +
            "copy or a failover to a lagging replica. Jobs, runtime-defined recurring jobs, pauses and throttle settings " +
            "written before may be gone. This node replaced the marker with {Marker} and pauses claims and recurring " +
            "occurrences while it reconciles: it writes its registration and code-defined recurring jobs again, and claims " +
            "resume {Wait} after that started, once running jobs have had a lease to re-assert themselves.")]
    public static partial void StoreWasReset(ILogger logger, string @namespace, long lastSeen, long marker, TimeSpan wait);

    [LoggerMessage(EventId = 4316, EventName = "StoreInitialised", Level = LogLevel.Information,
        Message = "This node initialised the generation marker of the Redis store in the namespace {Namespace}, which " +
            "had none: a new server, or one emptied before any running node saw its marker. Claims and recurring " +
            "occurrences start when the reconciliation ends, {Wait} from now, once this node has written its registration " +
            "and code-defined recurring jobs.")]
    public static partial void StoreInitialised(ILogger logger, string @namespace, TimeSpan wait);

    [LoggerMessage(EventId = 4317, EventName = "StoreReconciliationJoined", Level = LogLevel.Information,
        Message = "The Redis store in the namespace {Namespace} is reconciling generation marker {Marker}, after a reset " +
            "or on a new server, and this node joins in: it pauses its claims and recurring occurrences, writes its " +
            "registration and code-defined recurring jobs again, and resumes {Wait} after that started.")]
    public static partial void StoreReconciliationJoined(ILogger logger, string @namespace, long marker, TimeSpan wait);

    [LoggerMessage(EventId = 4318, EventName = "StoreReconciled", Level = LogLevel.Information,
        Message = "This node finished reconciling the Redis store in the namespace {Namespace} (generation marker " +
            "{Marker}): claims and recurring occurrences resume.")]
    public static partial void StoreReconciled(ILogger logger, string @namespace, long marker);

    [LoggerMessage(EventId = 4319, EventName = "GenerationDutyFailed", Level = LogLevel.Warning,
        Message = "This node recorded its heartbeat in the Redis store in the namespace {Namespace}, but a duty of the " +
            "generation marker that follows it failed: ending a reconciliation that was due, moving the marker forward, " +
            "or checking the record of a reset this node remembers. The heartbeat stands; the node runs the duty again at " +
            "its next claim or heartbeat, and checks the record at its next heartbeat.")]
    public static partial void GenerationDutyFailed(ILogger logger, string @namespace, Exception exception);

    [LoggerMessage(EventId = 4320, EventName = "StoreResetStateLost", Level = LogLevel.Error,
        Message = "Because the Redis store in the namespace {Namespace} was reset at {ResetAt}, " +
            "runtime-defined recurring jobs, the maintenance pause, queue pauses, runtime throttle limits and " +
            "recurring-job pauses may have been lost and are back at their defaults: a paused code-defined recurring job " +
            "is Active again. Nodes do not keep copies of them, so set again whatever is still needed. The reset is " +
            "recorded in the store as unacknowledged and keeps every node that uses the store Degraded until an operator " +
            "acknowledges it on the dashboard.")]
    public static partial void StoreResetStateLost(ILogger logger, string @namespace, DateTimeOffset resetAt);

    [LoggerMessage(EventId = 4321, EventName = "StoreResetRecordRestored", Level = LogLevel.Warning,
        Message = "The record of the reset of the Redis store in the namespace {Namespace} at {ResetAt}, which no operator " +
            "has acknowledged, was missing or held an older reset: the store lost data again without a reset being " +
            "detected, or the record was deleted or evicted. This node, which detected the reset, wrote the record again " +
            "as unacknowledged, so nodes stay Degraded until an operator acknowledges it on the dashboard.")]
    public static partial void StoreResetRecordRestored(ILogger logger, string @namespace, DateTimeOffset resetAt);

    [LoggerMessage(EventId = 4322, EventName = "StoreResetAcknowledged", Level = LogLevel.Information,
        Message = "This node found the reset of the Redis store in the namespace {Namespace} at {ResetAt} acknowledged by " +
            "an operator, and no longer keeps it to write its record again.")]
    public static partial void StoreResetAcknowledged(ILogger logger, string @namespace, DateTimeOffset resetAt);

    [LoggerMessage(EventId = 4323, EventName = "RunRecordRecreated", Level = LogLevel.Warning,
        Message = "The record of job {JobId}, which this node is running, was missing from the Redis store in the namespace " +
            "{Namespace} after a reset. The run's lease renewal or progress write re-created it as Processing, with its " +
            "lease, queue, concurrency key, unique key and recurring occurrence, so no second job is admitted beside it, " +
            "and the run goes on. Its history before the reset, its batch, its parent and its progress were lost.")]
    public static partial void RunRecordRecreated(ILogger logger, string jobId, string @namespace);

    [LoggerMessage(EventId = 4324, EventName = "DuplicateCancelledAfterReset", Level = LogLevel.Warning,
        Message = "Job {CancelledJobId} took the unique key of job {JobId}, which this node is running, while a reset of " +
            "the Redis store in the namespace {Namespace} had erased the running job's record. Re-creating that record " +
            "cancelled the duplicate with reason DuplicateAfterReset: it was created while claims were paused and never " +
            "ran. Enqueue it again once the running job has finished if it is still wanted.")]
    public static partial void DuplicateCancelledAfterReset(ILogger logger, string cancelledJobId, string jobId, string @namespace);

    [LoggerMessage(EventId = 4325, EventName = "RunOutcomeRecreated", Level = LogLevel.Warning,
        Message = "Job {JobId} (\"{JobName}\") finished on this node after a reset of the Redis store in the namespace " +
            "{Namespace} had erased its record, so its outcome is kept in a minimal record: {State}, recorded with reason " +
            "RecreatedAfterReset. A failure is dead-lettered and not retried; a success's result, and the job's " +
            "continuations and batch, were not kept.")]
    public static partial void RunOutcomeRecreated(ILogger logger, string jobId, string jobName, string @namespace, JobState state);

    [LoggerMessage(EventId = 4326, EventName = "LayoutVersionNotRestored", Level = LogLevel.Warning,
        Message = "This node started reconciling the Redis store in the namespace {Namespace}, but could not record key-layout " +
            "version {Version} again, which a reset may have erased with the rest of the store. Until it is recorded, the " +
            "health check reports the store's schema as version 0 and the node Unhealthy. The node tries again at its next " +
            "claim or heartbeat; a restart, which migrates the layout, records it too.")]
    public static partial void LayoutVersionNotRestored(ILogger logger, string @namespace, int version, Exception exception);

    [LoggerMessage(EventId = 4330, EventName = "WakeupNotPublished", Level = LogLevel.Warning,
        Message = "This node could not publish a Redis wake-up after a store write. The job store is not affected: other " +
            "nodes find the work it made available at their next poll, within PollInterval. The node goes on publishing " +
            "after its writes and logs WakeupsPublishedAgain once a publish succeeds.")]
    public static partial void WakeupNotPublished(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4331, EventName = "WakeupsPublishedAgain", Level = LogLevel.Information,
        Message = "This node publishes Redis wake-ups again, so other nodes are woken when it makes work available.")]
    public static partial void WakeupsPublishedAgain(ILogger logger);
}
