using Microsoft.Extensions.Logging;

namespace Bellhop.SqlServer;

/// <summary>The SQL Server store's log events. The event ids are stable: operators filter and alert on them.</summary>
internal static partial class SqlServerLog
{
    [LoggerMessage(EventId = 4100, EventName = "SqlServerMigrationLockWaiting", Level = LogLevel.Information,
        Message = "Another session holds the migration lock of the Bellhop schema \"{Schema}\", so it is migrating the " +
            "schema. This node waits for the lock, then reads the schema version again and applies only what is still missing.")]
    public static partial void MigrationLockWaiting(ILogger logger, string schema);

    [LoggerMessage(EventId = 4101, EventName = "SqlServerDeadlockRetried", Level = LogLevel.Warning,
        Message = "SQL Server chose the store's {Operation} as a deadlock's victim and rolled it back, so it changed " +
            "nothing; the store runs it again (attempt {Attempt} failed).")]
    public static partial void DeadlockRetried(ILogger logger, string operation, int attempt);

    [LoggerMessage(EventId = 4102, EventName = "SqlServerNotificationEventPositionsAhead", Level = LogLevel.Error,
        Message = "Notification rule {Rule} has read the events of the Bellhop schema \"{Schema}\" up to rowversion " +
            "{Position}, but the lowest rowversion still in use in this database is {Horizon}: the schema's rows were copied " +
            "into another database (a bacpac import, for one) whose rowversion counter is lower; a restore, a database copy " +
            "or a failover keeps the counter. The rule alerts none of the dead-letters, failed attempts or missed and late " +
            "occurrences it watches until the database's rowversions pass that position. To start every rule afresh, with " +
            "the alerts nodes stopped, set the event_xact of the schema's job_transitions and recurring_misses and the " +
            "start_xact of its recurring_occurrences that are not null to 0, and every position of its " +
            "notification_rule_versions (events_xact and starts_xact) to MIN_ACTIVE_ROWVERSION() as a bigint, and their " +
            "events_id and starts_id to 0.")]
    public static partial void NotificationEventPositionsAhead(ILogger logger, string rule, string schema, long position, long horizon);

    [LoggerMessage(EventId = 4103, EventName = "SqlServerNotificationRatesBehind", Level = LogLevel.Warning,
        Message = "The failure-rate counts of the Bellhop schema \"{Schema}\" fall behind the job transitions: an evaluation " +
            "counted {Transitions} transitions, the most it counts, and more were waiting. Failure-rate rules judge counts " +
            "that lag the store until the lease holder catches up; SqlServerNotificationRatesCaughtUp is logged once it has.")]
    public static partial void NotificationRatesBehind(ILogger logger, string schema, int transitions);

    [LoggerMessage(EventId = 4104, EventName = "SqlServerNotificationRatesCaughtUp", Level = LogLevel.Information,
        Message = "The failure-rate counts of the Bellhop schema \"{Schema}\" have caught up with the job transitions.")]
    public static partial void NotificationRatesCaughtUp(ILogger logger, string schema);
}
