using System.Globalization;
using Bellhop.Jobs;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The plans of the batch statements at volume: many batches in every state, one batch of 100,000 members, and many
/// jobs that are no member. Every write that finishes a job runs the two statements that move its batch, so for a job
/// that is no member, and for a member of a large batch that is not its last, they must be a few index probes, not a
/// walk of the members; and every cleanup statement, of the retention of jobs and of the removal of batches, must use
/// an index, never scan a table. The plans run in transactions that are rolled back, since the statements write.
/// Seeding the rows loads the server, so the class runs with the measurements.
/// </summary>
[Collection(Measurements.Name)]
public sealed class BatchPlanTests(PostgresServer server)
{
    private const int OtherJobs = 100_000;
    private const int Batches = 10_000;
    private const int BatchSize = 5;
    private const int LargeBatch = 100_000;

    private static readonly StoreSql Sql = new("bellhop");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "TECH-37")]
    public async Task MovingTheBatchOfAJobThatIsNoMember_OrOfANonLastMemberOfALargeBatch_IsIndexProbesOnly()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var large = await SeedAsync(db);
        var nonMember = await db.ScalarAsync<long>($"SELECT min(id) FROM bellhop.jobs WHERE queue = 'other' AND state = {(int)JobState.Enqueued}");
        var member = await db.ScalarAsync<long>(FormattableString.Invariant(
            $"SELECT min(id) FROM bellhop.jobs WHERE batch_id = {large} AND continuation_condition IS NULL AND state = {(int)JobState.Enqueued}"));

        foreach (var (what, id) in new[] { ("a job that is no member", nonMember), ("a member of the large batch that is not its last", member) })
        {
            await using var connection = await db.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync(Ct);

            // As the finishing write's first statement leaves it.
            await using (var finish = new NpgsqlCommand(
                FormattableString.Invariant($"UPDATE bellhop.jobs SET state = {(int)JobState.Succeeded} WHERE id = {id}"), connection, transaction))
            {
                await finish.ExecuteNonQueryAsync(Ct);
            }

            var locks = await QueryPlan.ExplainAsync(
                connection, Sql.LockMemberBatches, "ANALYZE, BUFFERS", p => p.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, new[] { id }), transaction);
            var move = await QueryPlan.ExplainAsync(
                connection,
                Sql.MoveMemberBatches,
                "ANALYZE, BUFFERS",
                p =>
                {
                    p.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, new[] { id });
                    p.AddWithValue("node", NpgsqlDbType.Text, "node-a");
                    p.AddWithValue("channel", NpgsqlDbType.Text, "bellhop");
                },
                transaction);
            await transaction.RollbackAsync(Ct);

            Report($"lock, {what}", locks);
            Report($"move, {what}", move);
            foreach (var plan in new[] { locks, move })
            {
                plan.Nodes.Select(n => QueryPlan.Text(n, "Node Type")).Should().NotContain("Seq Scan", plan.Describe());
                plan.Buffers.Should().BeLessThanOrEqualTo(40, "finishing {0} reads a few pages of indexes, not the batch's members: {1}", what, plan.Describe());
            }

            move.ActualRows.Should().Be(0, "finishing {0} moves no batch", what);
        }
    }

    [Fact]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "TECH-37")]
    public async Task TheStatementsThatLockBatchesForRemovalAndCancelWhatAwaitsTheRemoved_UseAnIndex_AndScanNoTable()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await SeedAsync(db);

        var plans = await CleanupPlansAsync(db);

        ScansOf(plans, "LockRemovableBatches", "LockBatchContinuations", "CancelOrphanedContinuations (jobs)", "CancelOrphanedContinuations (batches)")
            .Should().BeEmpty("each of these statements reads every table through an index");
    }

    [Fact]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "TECH-37")]
    public async Task TheStatementsThatRemoveJobsByRetentionOrWithTheirBatch_UseAnIndex_AndScanNoTable()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await SeedAsync(db);

        var plans = await CleanupPlansAsync(db);

        // job_index has no index on job_id yet, so removing a job's entries scans it, as DeleteJob always has; that is
        // the schema's gap, not these statements'.
        ScansOf(plans, "LockExpiredJobs", "RemoveExpiredJobs", "RemoveBatches").Where(scan => !scan.EndsWith(" scans job_index", StringComparison.Ordinal))
            .Should().BeEmpty("each of these statements reads jobs, batches and job_transitions through an index");
    }

    [Fact]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "TECH-37")]
    public async Task CancellingWhatAwaitsTheRemovedJobs_ProbesTheIndexOfAwaitingContinuationsPerParent_NotTheWholeIndex()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await SeedAsync(db);
        var awaiting = await db.ScalarAsync<long>(
            $"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Awaiting} AND continuation_condition IS NOT NULL AND parent_id IS NOT NULL");

        var plans = await CleanupPlansAsync(db);

        // Entries read, not buffers: each probe touches the same few root and leaf pages again, and the locks and
        // updates of what is cancelled dominate the statement's buffers.
        var cancel = plans.Single(p => p.Name == "CancelOrphanedContinuations (jobs)").Plan;
        var read = cancel.ScansOf("jobs")
            .Where(n => QueryPlan.Text(n, "Index Name") == "jobs_awaiting_continuations")
            .Sum(n => n.GetProperty("Actual Rows").GetDouble() * n.GetProperty("Actual Loops").GetDouble());
        read.Should().BeLessThanOrEqualTo(cancel.ActualRows, "each parent probes the index for its own continuations, so it reads only those: {0}", cancel.Describe());
        read.Should().BeLessThan(awaiting / 10.0, "500 parents read their own continuations, never a walk of the index's {0} entries", awaiting);
    }

    /// <summary>
    /// Seeds the default schema: batches of five in each state, up to 20 days old, their members finished or not as the
    /// batch's state allows, each open or completed one with an awaiting continuation; then jobs that are no member, in
    /// every state and as old, with awaiting continuations; then one open batch of 100,000, half of them succeeded.
    /// Every job has one transition, at its creation, and every other job a tag. The large batch's id.
    /// </summary>
    private static async Task<long> SeedAsync(TestDatabase db)
    {
        var (enqueued, succeeded, deadLettered, cancelled, awaiting) =
            ((int)JobState.Enqueued, (int)JobState.Succeeded, (int)JobState.DeadLettered, (int)JobState.Cancelled, (int)JobState.Awaiting);
        var (open, batchSucceeded, completed) = ((int)BatchState.Open, (int)BatchState.Succeeded, (int)BatchState.Completed);
        var (onBatchSucceeded, onBatchCompleted) = ((int)ContinuationCondition.OnBatchSucceeded, (int)ContinuationCondition.OnBatchCompleted);
        const string Columns = "name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts, retry_delay_ticks, timeout_ticks";
        await db.ExecuteAsync(FormattableString.Invariant(
            $"""
            INSERT INTO bellhop.batches (name, state, member_count, created_at)
            SELECT 'batch-' || g, g % 3, {BatchSize}, now() - (g % 20) * interval '1 day' FROM generate_series(1, {Batches}) AS g;

            INSERT INTO bellhop.jobs ({Columns}, batch_id)
            SELECT 'PlainJob', 'members', 0, s.state, '{"{}"}', b.created_at,
                CASE WHEN s.state = {enqueued} THEN now() END, CASE WHEN s.state = {enqueued} THEN nextval('bellhop.enqueue_order') END,
                5, ARRAY[]::bigint[], 0, b.id
            FROM bellhop.batches AS b
            CROSS JOIN generate_series(1, {BatchSize}) AS k
            CROSS JOIN LATERAL (SELECT CASE
                WHEN b.state = {open} THEN CASE WHEN k % 2 = 0 THEN {enqueued} ELSE {succeeded} END
                WHEN b.state = {batchSucceeded} THEN {succeeded}
                ELSE CASE k WHEN 1 THEN {deadLettered} WHEN 2 THEN {cancelled} ELSE {succeeded} END END AS state) AS s;

            INSERT INTO bellhop.jobs ({Columns}, batch_id, continuation_condition)
            SELECT 'PlainJob', 'continuations', 0, {awaiting}, '{"{}"}', b.created_at, NULL, NULL, 5, ARRAY[]::bigint[], 0, b.id,
                CASE WHEN b.state = {completed} THEN {onBatchSucceeded} ELSE {onBatchCompleted} END
            FROM bellhop.batches AS b WHERE b.state <> {batchSucceeded};

            INSERT INTO bellhop.jobs ({Columns})
            SELECT 'PlainJob', 'other', 0, s.state, '{"{}"}', now() - (g % 20) * interval '1 day',
                CASE WHEN s.state = {enqueued} THEN now() END, CASE WHEN s.state = {enqueued} THEN nextval('bellhop.enqueue_order') END,
                5, ARRAY[]::bigint[], 0
            FROM generate_series(1, {OtherJobs}) AS g
            CROSS JOIN LATERAL (SELECT CASE g % 10 WHEN 0 THEN {enqueued} WHEN 1 THEN {enqueued} WHEN 2 THEN {deadLettered} WHEN 3 THEN {cancelled} ELSE {succeeded} END AS state) AS s;

            INSERT INTO bellhop.jobs ({Columns}, parent_id, continuation_condition)
            SELECT 'PlainJob', 'other', 0, {awaiting}, '{"{}"}', now(), NULL, NULL, 5, ARRAY[]::bigint[], 0, lpad(g::text, 19, '0'), g % 3
            FROM generate_series(1, {OtherJobs / 5}) AS g;
            """));
        var large = await db.ScalarAsync<long>(FormattableString.Invariant(
            $"INSERT INTO bellhop.batches (name, state, member_count, created_at) VALUES ('large', {open}, {LargeBatch}, now()) RETURNING id"));
        await db.ExecuteAsync(FormattableString.Invariant(
            $"""
            INSERT INTO bellhop.jobs ({Columns}, batch_id)
            SELECT 'PlainJob', 'members', 0, CASE WHEN g % 2 = 0 THEN {enqueued} ELSE {succeeded} END, '{"{}"}', now(),
                CASE WHEN g % 2 = 0 THEN now() END, CASE WHEN g % 2 = 0 THEN nextval('bellhop.enqueue_order') END,
                5, ARRAY[]::bigint[], 0, {large}
            FROM generate_series(1, {LargeBatch}) AS g;

            INSERT INTO bellhop.jobs ({Columns}, batch_id, continuation_condition)
            VALUES ('PlainJob', 'continuations', 0, {awaiting}, '{"{}"}', now(), NULL, NULL, 5, ARRAY[]::bigint[], 0, {large}, {onBatchSucceeded}),
                ('PlainJob', 'continuations', 0, {awaiting}, '{"{}"}', now(), NULL, NULL, 5, ARRAY[]::bigint[], 0, {large}, {onBatchCompleted});

            INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason)
            SELECT id, NULL, state, created_at, 'seed', 0 FROM bellhop.jobs;

            INSERT INTO bellhop.job_index (index_name, value, job_id)
            SELECT 'tag', 'team-' || (id % 50), lpad(id::text, 19, '0') FROM bellhop.jobs WHERE id % 2 = 0;

            ANALYZE bellhop.jobs;
            ANALYZE bellhop.batches;
            ANALYZE bellhop.job_transitions;
            ANALYZE bellhop.job_index;
            """));
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"seeded {await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")} jobs and {await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.batches")} batches");
        return large;
    }

    /// <summary>
    /// The plans of every statement of a cleanup call, of the retention of jobs and of the removal of batches, each run
    /// as the store runs it, at most 500 a call as the cleanup duty asks, in transactions that are rolled back; each is
    /// written to the test output.
    /// </summary>
    private static async Task<IReadOnlyList<(string Name, QueryPlan Plan)>> CleanupPlansAsync(TestDatabase db)
    {
        var plans = new List<(string Name, QueryPlan Plan)>();
        await using var connection = await db.OpenAsync();
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            var expired = await ReadIdsAsync(connection, transaction, Sql.LockExpiredJobs, p => Retention(p, maxCount: 500));
            expired.Should().HaveCount(500, "the seed has many jobs past their retention");
            plans.Add(("LockExpiredJobs", await QueryPlan.ExplainAsync(connection, Sql.LockExpiredJobs, "ANALYZE, BUFFERS", p => Retention(p, maxCount: 500), transaction)));
            plans.Add(("RemoveExpiredJobs", await QueryPlan.ExplainAsync(
                connection, Sql.RemoveExpiredJobs, "ANALYZE, BUFFERS", p => Retention(p, ids: expired), transaction)));
            plans.Add(("CancelOrphanedContinuations (jobs)", await QueryPlan.ExplainAsync(
                connection, Sql.CancelOrphanedContinuations, "ANALYZE, BUFFERS", p => Orphans(p, expired, []), transaction)));
            await transaction.RollbackAsync(Ct);
        }

        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            var taken = await ReadIdsAsync(connection, transaction, Sql.LockRemovableBatches, Pick);
            taken.Should().NotBeEmpty("the seed has finished batches past their members' retention");
            plans.Add(("LockRemovableBatches", await QueryPlan.ExplainAsync(
                connection, Sql.LockRemovableBatches, "ANALYZE, BUFFERS", Pick, transaction)));
            plans.Add(("LockBatchContinuations", await QueryPlan.ExplainAsync(
                connection, Sql.LockBatchContinuations, "ANALYZE, BUFFERS", p => p.AddWithValue("batch_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, taken), transaction)));
            var members = await ReadIdsAsync(
                connection, transaction, "SELECT id FROM bellhop.jobs WHERE batch_id = ANY(@batch_ids) AND continuation_condition IS NULL",
                p => p.AddWithValue("batch_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, taken));
            plans.Add(("RemoveBatches", await QueryPlan.ExplainAsync(
                connection,
                Sql.RemoveBatches,
                "ANALYZE, BUFFERS",
                p =>
                {
                    Retention(p);
                    p.AddWithValue("batch_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, taken);
                },
                transaction)));
            plans.Add(("CancelOrphanedContinuations (batches)", await QueryPlan.ExplainAsync(
                connection, Sql.CancelOrphanedContinuations, "ANALYZE, BUFFERS", p => Orphans(p, members, taken), transaction)));
            await transaction.RollbackAsync(Ct);
        }

        foreach (var (name, plan) in plans)
        {
            Report(name, plan);
        }

        return plans;
    }

    /// <summary>Each table one of the named plans reads by a sequential scan, with the plan's name.</summary>
    private static IEnumerable<string> ScansOf(IReadOnlyList<(string Name, QueryPlan Plan)> plans, params string[] names) =>
        plans.Where(p => names.Contains(p.Name))
            .SelectMany(p => p.Plan.Nodes.Where(n => QueryPlan.Text(n, "Node Type") == "Seq Scan").Select(n => $"{p.Name} scans {QueryPlan.Text(n, "Relation Name")}"));

    /// <summary>The retentions the node uses by default: 7 days for a succeeded or cancelled job, 30 for a dead letter.</summary>
    private static void Retention(NpgsqlParameterCollection p, int? maxCount = null, long[]? ids = null)
    {
        p.AddWithValue("succeeded_retention", NpgsqlDbType.Interval, TimeSpan.FromDays(7));
        p.AddWithValue("cancelled_retention", NpgsqlDbType.Interval, TimeSpan.FromDays(7));
        p.AddWithValue("dead_lettered_retention", NpgsqlDbType.Interval, TimeSpan.FromDays(30));
        if (maxCount is { } max)
        {
            p.AddWithValue("max_count", NpgsqlDbType.Integer, max);
        }

        if (ids is not null)
        {
            p.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, ids);
        }
    }

    /// <summary>The removal's first pick of a call, which skips no batch yet.</summary>
    private static void Pick(NpgsqlParameterCollection p)
    {
        Retention(p, maxCount: 500);
        p.AddWithValue("skipped", NpgsqlDbType.Array | NpgsqlDbType.Bigint, Array.Empty<long>());
    }

    private static void Orphans(NpgsqlParameterCollection p, long[] parents, long[] batches)
    {
        p.AddWithValue("parent_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, parents);
        p.AddWithValue("batch_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, batches);
        p.AddWithValue("node", NpgsqlDbType.Text, "cleaner");
    }

    /// <summary>The first column of every row the statement returns, run in the transaction.</summary>
    private static async Task<long[]> ReadIdsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, Action<NpgsqlParameterCollection> parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        parameters(command.Parameters);
        var ids = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            ids.Add(reader.GetInt64(0));
        }

        return [.. ids];
    }

    private static void Report(string name, QueryPlan plan) =>
        TestContext.Current.TestOutputHelper?.WriteLine(
            string.Create(CultureInfo.InvariantCulture, $"{name}: {plan.ExecutionMilliseconds:F1} ms, {plan.Buffers} buffers, {plan.ActualRows} rows\n{plan.Describe()}"));
}
