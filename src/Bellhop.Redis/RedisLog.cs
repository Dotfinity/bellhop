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
}
