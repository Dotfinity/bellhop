namespace Bellhop.Sqlite;

/// <summary>
/// The statements the SQLite store runs, written once for its table prefix. Each runs on its own, or inside the
/// transaction its caller opens: a write in the write transaction every write takes, so what a statement reads before
/// it writes cannot change in between.
/// </summary>
/// <remarks>
/// <para>
/// States and reasons are written into the text as numbers, not passed as parameters: SQLite uses a partial index only
/// when the query's WHERE repeats the index's own terms, literal values included.
/// </para>
/// <para>
/// The namespace is the parameter <c>@namespace</c>, which the store gives every command, so one text serves every
/// namespace. Times are parameters in UTC ticks from the store's clock; no statement reads SQLite's own time.
/// </para>
/// </remarks>
internal sealed class SqliteStoreSql
{
    /// <summary>The counter that orders jobs as they enter Enqueued.</summary>
    public const string EnqueueOrderCounter = "enqueue_order";

    /// <summary>The counter job leases and the notification lease draw their tokens from.</summary>
    public const string LeaseTokensCounter = "lease_tokens";

    /// <summary>The counter recurring jobs draw their versions from.</summary>
    public const string RecurringVersionsCounter = "recurring_versions";

    /// <summary>Whether a table exists, by its name as SQLite's catalog keeps it (unquoted): one row, 0 or 1.</summary>
    public const string TableExists = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name)";

    /// <summary>Turns on write-ahead logging, so reads run beside a write. It cannot run inside a transaction.</summary>
    public const string WriteAheadLogging = "PRAGMA journal_mode = WAL";

    /// <summary>Begins a write transaction, waiting for SQLite's write lock.</summary>
    public const string BeginImmediate = "BEGIN IMMEDIATE";

    public const string Commit = "COMMIT";

    public SqliteStoreSql(string prefix)
    {
        StoreStateTableName = $"{prefix}_store_state";

        StoreState = TablePrefix.Quote(prefix, "store_state");
        Counters = TablePrefix.Quote(prefix, "counters");
        Jobs = TablePrefix.Quote(prefix, "jobs");
        JobTransitions = TablePrefix.Quote(prefix, "job_transitions");
        JobIndex = TablePrefix.Quote(prefix, "job_index");
        JobLogLines = TablePrefix.Quote(prefix, "job_log_lines");
        Batches = TablePrefix.Quote(prefix, "batches");
        Queues = TablePrefix.Quote(prefix, "queues");
        Throttles = TablePrefix.Quote(prefix, "throttles");
        ThrottleStarts = TablePrefix.Quote(prefix, "throttle_starts");
        Nodes = TablePrefix.Quote(prefix, "nodes");
        RecurringJobs = TablePrefix.Quote(prefix, "recurring_jobs");
        RecurringOccurrences = TablePrefix.Quote(prefix, "recurring_occurrences");
        RecurringOutcomes = TablePrefix.Quote(prefix, "recurring_outcomes");
        RecurringMisses = TablePrefix.Quote(prefix, "recurring_misses");
        NotificationLease = TablePrefix.Quote(prefix, "notification_lease");
        NotificationRuleSet = TablePrefix.Quote(prefix, "notification_rule_set");
        NotificationRules = TablePrefix.Quote(prefix, "notification_rules");
        NotificationDeliveries = TablePrefix.Quote(prefix, "notification_deliveries");
        NotificationRuleCooldowns = TablePrefix.Quote(prefix, "notification_rule_cooldowns");
        NotificationRuleVersions = TablePrefix.Quote(prefix, "notification_rule_versions");
        NotificationEventMarks = TablePrefix.Quote(prefix, "notification_event_marks");
        NotificationRateProgress = TablePrefix.Quote(prefix, "notification_rate_progress");
        NotificationRateTotals = TablePrefix.Quote(prefix, "notification_rate_totals");
        NotificationRateCounts = TablePrefix.Quote(prefix, "notification_rate_counts");

        StoredVersion = $"SELECT schema_version FROM {StoreState}";
        NextCounter = $"UPDATE {Counters} SET value = value + 1 WHERE name = @counter RETURNING value";
    }

    /// <summary>The version table's name as SQLite's catalog keeps it, for <see cref="TableExists"/>.</summary>
    public string StoreStateTableName { get; }

    // Each table's name, quoted: see the migrations for what each holds.
    public string StoreState { get; }

    public string Counters { get; }

    public string Jobs { get; }

    public string JobTransitions { get; }

    public string JobIndex { get; }

    public string JobLogLines { get; }

    public string Batches { get; }

    public string Queues { get; }

    public string Throttles { get; }

    public string ThrottleStarts { get; }

    public string Nodes { get; }

    public string RecurringJobs { get; }

    public string RecurringOccurrences { get; }

    public string RecurringOutcomes { get; }

    public string RecurringMisses { get; }

    public string NotificationLease { get; }

    public string NotificationRuleSet { get; }

    public string NotificationRules { get; }

    public string NotificationDeliveries { get; }

    public string NotificationRuleCooldowns { get; }

    public string NotificationRuleVersions { get; }

    public string NotificationEventMarks { get; }

    public string NotificationRateProgress { get; }

    public string NotificationRateTotals { get; }

    public string NotificationRateCounts { get; }

    public string StoredVersion { get; }

    /// <summary>
    /// Issues the next value of the counter <c>@counter</c>: one row with it. Run inside a write transaction, so no
    /// value is issued twice.
    /// </summary>
    public string NextCounter { get; }
}
