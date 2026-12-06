using System.Globalization;
using System.Reflection;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// The plans of the statements a rule evaluation runs, at volume: each must find its rows through its index, and read a
/// number of buffers set by its page (MaxFirings, the threshold, the subjects it fires for), not by the size of jobs,
/// job_transitions, nodes or the recurring tables. The statements are the evaluator's own, read from it; the writing ones
/// run in a transaction that is rolled back. Seeding the rows loads the server, so the class runs with the measurements.
/// </summary>
[Collection(Measurements.Name)]
public sealed class EvaluationPlanTests(PostgresServer server)
{
    private const int _rows = 50_000;

    private const int _page = 100;

    // The evaluator holds its statements in fields; the delivery decision it would call is never reached by EXPLAIN.
    private static readonly PostgreSqlRuleEvaluator _evaluator = new("bellhop", (_, _, _, _, _) => throw new InvalidOperationException("EXPLAIN creates no delivery."));

    private static readonly string[] _jobTables = ["jobs", "job_transitions"];

    // Before every heartbeat the lost-node read is given: the database's clock decides the rest.
    private static readonly DateTimeOffset _longAgo = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "REQ-401")]
    [Trait("Req", "TECH-37")]
    [InlineData("_deadLetters", 0)]
    [InlineData("_failedAttempts", 1)]
    [InlineData("_failedAttempts", 3)]
    public async Task TheDeadLetterAndFailedAttemptReads_UseTheirPartialIndexes_AndReadOnePage(string statement, int attempt)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync(Invariant(
            $"""
            {InsertJobs("g % 50", JobState.DeadLettered)};
            INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason, attempt)
            SELECT j.id, s.from_state, s.to_state, now(), 'runner', s.reason, s.attempt
            FROM bellhop.jobs AS j
            CROSS JOIN (VALUES
                ({(int)JobState.Enqueued}, {(int)JobState.Processing}, {(int)JobTransitionReason.Claimed}, NULL::integer),
                ({(int)JobState.Processing}, {(int)JobState.Failed}, {(int)JobTransitionReason.Failed}, 1),
                ({(int)JobState.Processing}, {(int)JobState.DeadLettered}, {(int)JobTransitionReason.AttemptsExhausted}, 2)
            ) AS s(from_state, to_state, reason, attempt);
            ANALYZE bellhop.jobs;
            ANALYZE bellhop.job_transitions;
            """));

        var plan = await ExplainAsync(db, statement, p =>
        {
            AddEventPage(p);
            p.AddWithValue("attempt", NpgsqlDbType.Integer, attempt);
        });

        ExpectIndexBound(plan, _jobTables, maxBuffers: 60);
        plan.ActualRows.Should().BeLessThanOrEqualTo(_page + 1, "one row for the horizon, at most a page of events");
    }

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-37")]
    public async Task TheMissRead_UsesItsPartialIndex_AndReadsOnePage()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync(Invariant(
            $"""
            INSERT INTO bellhop.recurring_misses (name, first_missed, last_missed, missed_count, dropped_count, dropped_by, recorded_at,
                occurrence_ids, occurrence_states, occurrence_skip_reasons, occurrence_scheduled_for, occurrence_job_ids)
            SELECT 'r-' || (g % 500), now(), now(), 1, 1, {(int)RecurringMissDropReason.Paused}, now(), '{"{}"}', '{"{}"}', '{"{}"}', '{"{}"}', '{"{}"}'
            FROM generate_series(1, {_rows}) AS g;
            ANALYZE bellhop.recurring_misses;
            """));

        var plan = await ExplainAsync(db, "_misses", AddEventPage);

        ExpectIndexBound(plan, ["recurring_misses"], maxBuffers: 30);
    }

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-37")]
    public async Task TheOccurrenceStartRead_UsesItsPartialIndex_AndProbesEachOccurrenceByItsKey()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync(Invariant(
            $"""
            INSERT INTO bellhop.recurring_occurrences (name, state, scheduled_for)
            SELECT 'r-' || (g % 500), {(int)RecurringOccurrenceState.Started}, now() - interval '1 hour'
            FROM generate_series(1, {_rows}) AS g;
            {InsertJobs("g % 50", JobState.Succeeded)};
            UPDATE bellhop.jobs SET occurrence_id = id - (SELECT min(id) FROM bellhop.jobs) + (SELECT min(id) FROM bellhop.recurring_occurrences) WHERE id % 2 = 0;
            ANALYZE bellhop.jobs;
            ANALYZE bellhop.recurring_occurrences;
            """));

        var plan = await ExplainAsync(db, "_occurrenceStarts", p =>
        {
            AddEventPage(p);
            p.AddWithValue("tolerance_us", NpgsqlDbType.Bigint, 60_000_000L);
        });

        ExpectIndexBound(plan, ["jobs", "recurring_occurrences"], maxBuffers: 400);
    }

    [Fact]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "TECH-37")]
    public async Task TheLostNodeRead_UsesTheHeartbeatIndex_AndReadsOnePage()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync(Invariant(
            $"""
            INSERT INTO bellhop.nodes (node, names, recurring_jobs, last_heartbeat_at)
            SELECT 'node-' || g, '{"{PlainJob}"}', '{"{}"}', now() - g * interval '1 second'
            FROM generate_series(1, {_rows}) AS g;
            ANALYZE bellhop.nodes;
            """));

        var plan = await ExplainAsync(db, "_lostNodes", p =>
        {
            p.AddWithValue("lost_after_us", NpgsqlDbType.Bigint, 300_000_000L);
            p.AddWithValue("after_at", NpgsqlDbType.TimestampTz, _longAgo);
            p.AddWithValue("after_node", NpgsqlDbType.Text, DBNull.Value);
            p.AddWithValue("max_count", NpgsqlDbType.Integer, _page);
        });

        ExpectIndexBound(plan, ["nodes"], maxBuffers: 30);
        plan.ActualRows.Should().Be(_page, "most nodes are lost, and a page of them is read");
    }

    [Fact]
    [Trait("Req", "REQ-405")]
    [Trait("Req", "TECH-37")]
    public async Task TheDeepQueueRead_SkipsFromQueueToQueue_AndProbesEachAtTheThreshold_HoweverDeepTheQueue()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync(Invariant(
            $"""
            {InsertJobs("g % 50", JobState.Enqueued, queue: "CASE WHEN g % 2 = 0 THEN 'deep' ELSE 'q-' || (g % 20) END")};
            {InsertJobs("g % 50", JobState.Succeeded)};
            ANALYZE bellhop.jobs;
            """));

        var plan = await ExplainAsync(db, "_deepQueues", p =>
        {
            p.AddWithValue("rule", NpgsqlDbType.Text, "depth");
            p.AddWithValue("max_count", NpgsqlDbType.Integer, _page);
            p.AddWithValue("depth", NpgsqlDbType.Bigint, 100L);
        });

        // Each probe reads the threshold's entries of its queue's index, 25,000 deep or 2,500.
        ExpectIndexBound(plan, _jobTables, maxBuffers: 800);
        plan.ActualRows.Should().Be(11, "deep and the ten odd queues hold more than 100 jobs each");
    }

    [Fact]
    [Trait("Req", "REQ-406")]
    [Trait("Req", "TECH-37")]
    public async Task TheStarvedKeyRead_ProbesOnlyTheKeysAtTheirLimit_ThroughTheProcessingAndWaitingIndexes()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync(Invariant(
            $"""
            {InsertJobs("g % 50", JobState.Enqueued, concurrencyKey: "'k-' || (g % 1000)", rateLimitKey: "'r-' || (g % 1000)")};
            UPDATE bellhop.jobs SET enqueued_at = now() - interval '1 hour';
            {InsertJobs("g % 50", JobState.Succeeded)};
            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, max_attempts, retry_delay_ticks, timeout_ticks, concurrency_key)
            SELECT 'PlainJob', 'work', 0, {(int)JobState.Processing}, '{"{}"}', now(), 5, ARRAY[]::bigint[], 0, 'k-' || g
            FROM generate_series(1, 20) AS g;
            INSERT INTO bellhop.throttles (key, rate_limit, window_ticks, sliding)
            SELECT 'r-' || g, 10, 36000000000, true FROM generate_series(1, 20) AS g;
            INSERT INTO bellhop.throttle_starts (key, started_at)
            SELECT 'r-' || (g % 20 + 1), now() - interval '1 minute' FROM generate_series(1, 400) AS g;
            ANALYZE bellhop.jobs;
            ANALYZE bellhop.throttles;
            ANALYZE bellhop.throttle_starts;
            """));

        var plan = await ExplainAsync(db, "_starvedKeys", p =>
        {
            p.AddWithValue("rule", NpgsqlDbType.Text, "throttles");
            p.AddWithValue("max_count", NpgsqlDbType.Integer, _page);
            p.AddWithValue("tolerance_us", NpgsqlDbType.Bigint, 60_000_000L);
        });

        // Each key at its limit costs a few probes: the throttles and their starts are read per key, not per job.
        ExpectIndexBound(plan, _jobTables, maxBuffers: 600);
        plan.ActualRows.Should().Be(40, "20 concurrency keys are full and 20 rate-limit keys used up, each with a job waiting an hour");
    }

    [Fact]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-37")]
    public async Task TheNotStartedRead_UsesTheNextRunAndWaitingOccurrenceIndexes()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync(Invariant(
            $"""
            INSERT INTO bellhop.recurring_jobs (name, origin, state, job_name, schedule, time_mode, misfire_policy, overlap_policy, orphan_policy,
                allow_runtime_override, next_run_at, version)
            SELECT 'r-' || g, 0, {(int)RecurringJobState.Active}, 'PlainJob', '0 * * * *', 0, 0, 0, 0, false,
                CASE WHEN g <= 5 THEN now() - interval '1 hour' ELSE now() + interval '1 hour' END, 1
            FROM generate_series(1, {_rows}) AS g;
            INSERT INTO bellhop.recurring_occurrences (name, state, scheduled_for)
            SELECT 'r-' || g, CASE WHEN g <= 5 THEN {(int)RecurringOccurrenceState.Waiting} ELSE {(int)RecurringOccurrenceState.Started} END,
                now() - interval '2 hours'
            FROM generate_series(1, {_rows}) AS g;
            ANALYZE bellhop.recurring_jobs;
            ANALYZE bellhop.recurring_occurrences;
            """));

        var plan = await ExplainAsync(db, "_lateRecurringJobs", p =>
        {
            p.AddWithValue("rule", NpgsqlDbType.Text, "late");
            p.AddWithValue("max_count", NpgsqlDbType.Integer, _page);
            p.AddWithValue("tolerance_us", NpgsqlDbType.Bigint, 300_000_000L);
        });

        ExpectIndexBound(plan, ["recurring_jobs", "recurring_occurrences"], maxBuffers: 60);
        plan.ActualRows.Should().Be(5);
    }

    [Fact]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-37")]
    public async Task TheRateCatchUp_ReadsOnlyTheTransitionsAfterTheLastCounted_ByPrimaryKey()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync(Invariant(
            $"""
            {InsertJobs("g % 50", JobState.Succeeded, rows: 4 * _rows)};
            INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason)
            SELECT j.id, {(int)JobState.Processing}, {(int)JobState.Succeeded}, now(), 'runner', {(int)JobTransitionReason.Succeeded}
            FROM bellhop.jobs AS j;
            INSERT INTO bellhop.notification_rate_progress (singleton, last_transition)
            SELECT true, max(id) - 500 FROM bellhop.job_transitions;
            ANALYZE bellhop.jobs;
            ANALYZE bellhop.job_transitions;
            """));

        var plan = await ExplainAsync(db, "_countRates", _ => { });

        ExpectIndexBound(plan, _jobTables, maxBuffers: 3_000);
    }

    [Theory]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-37")]
    [InlineData("_failingNames")]
    [InlineData("_pruneRates")]
    public async Task TheRateReadAndPrune_ProbeEachJobNamesCountsByTheirKey_HoweverManyMinutesAreKept_TheOlderThan30DaysIncluded(string statement)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await db.ExecuteAsync(Invariant(
            $"""
            INSERT INTO bellhop.notification_rate_totals (name, attempts, failures, minute)
            SELECT 'n-' || g, 100000, 50000, date_trunc('minute', now()) FROM generate_series(1, 50) AS g;
            INSERT INTO bellhop.notification_rate_counts (name, minute, attempts, failures)
            SELECT 'n-' || n, date_trunc('minute', now()) - m * interval '10 minutes', 100000 - m, 50000 - m
            FROM generate_series(1, 50) AS n CROSS JOIN generate_series(0, 4321) AS m;
            ANALYZE bellhop.notification_rate_totals;
            ANALYZE bellhop.notification_rate_counts;
            """));

        var plan = await ExplainAsync(db, statement, p =>
        {
            p.AddWithValue("rule", NpgsqlDbType.Text, "rate");
            p.AddWithValue("max_count", NpgsqlDbType.Integer, _page);
            p.AddWithValue("threshold", NpgsqlDbType.Double, 0.25);
            p.AddWithValue("window_us", NpgsqlDbType.Bigint, 3_600_000_000L);
        });

        ExpectIndexBound(plan, ["notification_rate_counts"], maxBuffers: 1_500);
    }

    private static string Statement(string field) =>
        (string)(typeof(PostgreSqlRuleEvaluator).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(_evaluator)
            ?? throw new InvalidOperationException($"The evaluator has no statement {field}."));

    private static async Task<QueryPlan> ExplainAsync(TestDatabase db, string statement, Action<NpgsqlParameterCollection> parameters)
    {
        await using var connection = await db.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var plan = await QueryPlan.ExplainAsync(connection, Statement(statement), "ANALYZE, BUFFERS", parameters, transaction);
        await transaction.RollbackAsync(Ct);
        TestContext.Current.TestOutputHelper?.WriteLine($"{statement}: {plan.ExecutionMilliseconds:F1} ms, {plan.Buffers} buffers:\n{plan.Describe()}");
        return plan;
    }

    private static void ExpectIndexBound(QueryPlan plan, string[] tables, int maxBuffers)
    {
        plan.Nodes.Where(n => QueryPlan.Text(n, "Node Type") == "Seq Scan").Select(n => QueryPlan.Text(n, "Relation Name"))
            .Should().NotIntersectWith(tables, plan.Describe());
        plan.Buffers.Should().BeLessThanOrEqualTo(maxBuffers, "a page's worth, not the table's thousands of pages:\n{0}", plan.Describe());
    }

    // The first page of events after the start of a version that has read nothing yet.
    private static void AddEventPage(NpgsqlParameterCollection p)
    {
        p.AddWithValue("after_xact", NpgsqlDbType.Bigint, 0L);
        p.AddWithValue("after_id", NpgsqlDbType.Bigint, 0L);
        p.AddWithValue("max_count", NpgsqlDbType.Integer, _page);
    }

    private static string InsertJobs(
        string name, JobState state, string queue = "'work'", string concurrencyKey = "NULL", string rateLimitKey = "NULL", int rows = _rows) => Invariant(
        $"""
        INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, max_attempts, retry_delay_ticks, timeout_ticks,
            enqueued_at, enqueue_order, concurrency_key, rate_limit_key)
        SELECT 'job-' || ({name}), {queue}, 0, {(int)state}, '{"{}"}', now(), 5, ARRAY[]::bigint[], 0,
            CASE WHEN {(int)state} = {(int)JobState.Enqueued} THEN now() END,
            CASE WHEN {(int)state} = {(int)JobState.Enqueued} THEN nextval('bellhop.enqueue_order') END,
            {concurrencyKey}, {rateLimitKey}
        FROM generate_series(1, {rows}) AS g
        """);

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
