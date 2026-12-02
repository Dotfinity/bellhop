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

    [LoggerMessage(EventId = 4003, EventName = "NotificationEventPositionsAhead", Level = LogLevel.Error,
        Message = "Notification rule {Rule} has read the events of the Bellhop schema \"{Schema}\" up to transaction " +
            "{Position}, but the oldest transaction running on this PostgreSQL server is {Horizon}: the database was " +
            "restored or replicated into another cluster, whose transaction ids are lower. The rule alerts none of the " +
            "dead-letters, failed attempts or missed and late occurrences it watches until the server's transactions pass " +
            "that position. Reset the positions as docs/production.md says under \"Moving the database to another cluster\".")]
    public static partial void NotificationEventPositionsAhead(ILogger logger, string rule, string schema, long position, long horizon);

    [LoggerMessage(EventId = 4004, EventName = "NotificationRatesBehind", Level = LogLevel.Warning,
        Message = "The failure-rate counts of the Bellhop schema \"{Schema}\" fall behind the job transitions: an evaluation " +
            "counted {Transitions} transitions, the most it counts, and more were waiting. Failure-rate rules judge counts " +
            "that lag the store until the lease holder catches up; NotificationRatesCaughtUp is logged once it has.")]
    public static partial void NotificationRatesBehind(ILogger logger, string schema, int transitions);

    [LoggerMessage(EventId = 4005, EventName = "NotificationRatesCaughtUp", Level = LogLevel.Information,
        Message = "The failure-rate counts of the Bellhop schema \"{Schema}\" have caught up with the job transitions.")]
    public static partial void NotificationRatesCaughtUp(ILogger logger, string schema);
}
