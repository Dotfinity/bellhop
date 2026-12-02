using Microsoft.Extensions.Logging;

namespace Bellhop.Sqlite;

/// <summary>The SQLite store's log events. The event ids are stable: operators filter and alert on them.</summary>
internal static partial class SqliteLog
{
    // The name differs from the PostgreSQL store's event 4000, as an event name names one event across every package.
    [LoggerMessage(EventId = 4200, EventName = "SqliteMigrationLockWaiting", Level = LogLevel.Information,
        Message = "Another connection holds the write lock of the SQLite database whose Bellhop tables have the prefix " +
            "\"{TablePrefix}\", so it may be migrating the schema. This node waits for the lock, then reads the schema " +
            "version again and applies only what is still missing.")]
    public static partial void MigrationLockWaiting(ILogger logger, string tablePrefix);

    [LoggerMessage(EventId = 4201, EventName = "SqliteNotificationRatesBehind", Level = LogLevel.Warning,
        Message = "The failure-rate counts of the SQLite database whose Bellhop tables have the prefix \"{TablePrefix}\" " +
            "fall behind the job transitions: an evaluation counted {Transitions} transitions, the most it counts, and more " +
            "were waiting. Failure-rate rules judge counts that lag the store until the lease holder catches up; " +
            "SqliteNotificationRatesCaughtUp is logged once it has.")]
    public static partial void NotificationRatesBehind(ILogger logger, string tablePrefix, int transitions);

    [LoggerMessage(EventId = 4202, EventName = "SqliteNotificationRatesCaughtUp", Level = LogLevel.Information,
        Message = "The failure-rate counts of the SQLite database whose Bellhop tables have the prefix \"{TablePrefix}\" " +
            "have caught up with the job transitions.")]
    public static partial void NotificationRatesCaughtUp(ILogger logger, string tablePrefix);
}
