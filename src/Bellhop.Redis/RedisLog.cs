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
}
