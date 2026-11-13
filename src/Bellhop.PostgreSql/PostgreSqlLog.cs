using Microsoft.Extensions.Logging;

namespace Bellhop.PostgreSql;

/// <summary>The PostgreSQL store's log events. The event ids are stable: operators filter and alert on them.</summary>
internal static partial class PostgreSqlLog
{
    [LoggerMessage(EventId = 4000, EventName = "MigrationLockWaiting", Level = LogLevel.Information,
        Message = "Another session holds the migration lock of the Bellhop schema \"{Schema}\", so it is migrating the " +
            "schema. This node waits for the lock, then reads the schema version again and applies only what is still missing.")]
    public static partial void MigrationLockWaiting(ILogger logger, string schema);
}
