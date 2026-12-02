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

    [LoggerMessage(EventId = 4330, EventName = "WakeupNotPublished", Level = LogLevel.Warning,
        Message = "This node could not publish a Redis wake-up after a store write. The job store is not affected: other " +
            "nodes find the work it made available at their next poll, within PollInterval. The node goes on publishing " +
            "after its writes and logs WakeupsPublishedAgain once a publish succeeds.")]
    public static partial void WakeupNotPublished(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4331, EventName = "WakeupsPublishedAgain", Level = LogLevel.Information,
        Message = "This node publishes Redis wake-ups again, so other nodes are woken when it makes work available.")]
    public static partial void WakeupsPublishedAgain(ILogger logger);
}
