using Microsoft.Extensions.Logging;

namespace Bellhop.Redis;

/// <summary>The Redis store's log events. The event ids are stable: operators filter and alert on them.</summary>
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
        Message = "The connection on which this node receives the Redis store's wake-ups failed ({FailureType}). Until it " +
            "returns, the node finds new work only by polling; the client connects again and subscribes again by itself.")]
    public static partial void WakeupsLost(ILogger logger, string failureType, Exception? exception);

    [LoggerMessage(EventId = 4303, EventName = "WakeupsRestored", Level = LogLevel.Information,
        Message = "The connection on which this node receives the Redis store's wake-ups is back, and its subscriptions with " +
            "it. The node claims once at once, for work that arrived while it was lost.")]
    public static partial void WakeupsRestored(ILogger logger);

    [LoggerMessage(EventId = 4304, EventName = "WakeupsNotSubscribed", Level = LogLevel.Warning,
        Message = "This node could not subscribe to the Redis store's wake-up channels. It finds new work by polling, and " +
            "tries to subscribe again when it next waits for work, or, for a queue's channel, when it next claims from the queue.")]
    public static partial void WakeupsNotSubscribed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4305, EventName = "WakeupsNotUnsubscribed", Level = LogLevel.Warning,
        Message = "The Redis store could not send the UNSUBSCRIBE of a wake-up channel, after a failed subscription or as " +
            "it was disposed. The subscription ends with the multiplexer's subscription connection; until then, its messages are ignored.")]
    public static partial void WakeupsNotUnsubscribed(ILogger logger, Exception exception);
}
