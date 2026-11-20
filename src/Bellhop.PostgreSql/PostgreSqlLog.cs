using Microsoft.Extensions.Logging;

namespace Bellhop.PostgreSql;

/// <summary>The PostgreSQL store's log events. The event ids are stable: operators filter and alert on them.</summary>
internal static partial class PostgreSqlLog
{
    [LoggerMessage(EventId = 4000, EventName = "MigrationLockWaiting", Level = LogLevel.Information,
        Message = "Another session holds the migration lock of the Bellhop schema \"{Schema}\", so it is migrating the " +
            "schema. This node waits for the lock, then reads the schema version again and applies only what is still missing.")]
    public static partial void MigrationLockWaiting(ILogger logger, string schema);

    [LoggerMessage(EventId = 4001, EventName = "NotificationsLost", Level = LogLevel.Warning,
        Message = "The connection on which this node listens for new work in the Bellhop schema \"{Schema}\" was lost or " +
            "could not be opened. The node still claims every job, polling every PollInterval, and connects again at its next " +
            "poll; NotificationsRestored is logged once it listens again.")]
    public static partial void NotificationsLost(ILogger logger, string schema, Exception exception);

    [LoggerMessage(EventId = 4002, EventName = "NotificationsRestored", Level = LogLevel.Information,
        Message = "This node listens for new work in the Bellhop schema \"{Schema}\" again, so it is woken when work arrives.")]
    public static partial void NotificationsRestored(ILogger logger, string schema);
}
