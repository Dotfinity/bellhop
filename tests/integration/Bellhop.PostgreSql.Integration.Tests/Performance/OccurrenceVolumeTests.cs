using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// The plan of the read every occurrence decision makes, of a name's waiting occurrences and its started ones whose job
/// is active, at volume. Occurrences are never removed, so one name's history grows for as long as it runs, while the
/// active jobs of all names are few or many. Each plan runs in a transaction that is rolled back, since the statement
/// locks the jobs it finds. Seeding hundreds of thousands of rows loads the server, so the class runs with the
/// measurements.
/// </summary>
[Collection(Measurements.Name)]
public sealed class OccurrenceVolumeTests(PostgresServer server)
{
    private const string _hot = "tenant-00042/report";
    private const int _history = 200_000;
    private const int _otherNames = 100_000;
    private const int _queried = 5;

    private static readonly StoreSql _sql = new("bellhop");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-45")]
    public async Task TheOpenOccurrencesOfANameWithALongHistory_AreReadWithoutAScan()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var open = await occurrences.CreateAsync(_hot, OverlapPolicy.Allow);
        var waiting = await occurrences.CreateAsync(_hot, OverlapPolicy.Queue);
        (open.Occurrence.State, waiting.Occurrence.State).Should().Be((RecurringOccurrenceState.Started, RecurringOccurrenceState.Waiting));
        await CloneStartedAsync(db, open.Job!.Id, _history, "'" + _hot + "'", JobState.Succeeded);

        var plan = await ExplainAsync(db, _hot);

        Report($"{_hot} with {_history} finished occurrences, 1 open and 1 waiting: {plan.ExecutionMilliseconds:F1} ms, {plan.Buffers} buffers:\n{plan.Describe()}");
        ShouldScanNoTable(plan);
        plan.ActualRows.Should().Be(2, "the open occurrence and the waiting one are all that can be in the way");
        plan.Buffers.Should().BeLessThanOrEqualTo(50, "the read starts from the few active occurrence jobs, not the name's history, a walk of which is thousands of pages");
    }

    [Fact]
    [Trait("Req", "TECH-45")]
    public async Task TheOpenOccurrencesOfOneName_AreReadWithoutAScan_AmongManyNamesWithAnActiveJob()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        OccurrenceDecision? first = null;
        for (var i = 0; i < _queried; i++)
        {
            var decision = await occurrences.CreateAsync(_hot, OverlapPolicy.Allow);
            decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
            first ??= decision;
        }

        await CloneStartedAsync(db, first!.Job!.Id, _otherNames, "format('tenant-%s/sync', lpad(g::text, 6, '0'))", JobState.Enqueued);

        var plan = await ExplainAsync(db, _hot);

        Report($"{_hot} with {_queried} open occurrences among {_otherNames} other names with one each: {plan.ExecutionMilliseconds:F1} ms, {plan.Buffers} buffers:\n{plan.Describe()}");
        ShouldScanNoTable(plan);
        plan.ActualRows.Should().Be(_queried, "each of the name's started occurrences has an active job");
        plan.Buffers.Should().BeLessThanOrEqualTo(100, "the read starts from the name's occurrences, not every active occurrence job, a walk of which is thousands of pages");
    }

    private static void ShouldScanNoTable(QueryPlan plan) =>
        plan.Nodes.Select(n => QueryPlan.Text(n, "Node Type")).Should().NotContain("Seq Scan");

    private static async Task<QueryPlan> ExplainAsync(TestDatabase db, string name)
    {
        await using var connection = await db.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var plan = await QueryPlan.ExplainAsync(connection, _sql.GetOpenOccurrences, "ANALYZE, BUFFERS", p => p.AddWithValue("name", name), transaction);
        await transaction.RollbackAsync(Ct);
        return plan;
    }

    /// <summary>
    /// Adds <paramref name="count"/> started occurrences named by the SQL expression <paramref name="name"/> (of the
    /// series' <c>g</c>), each with a clone of <paramref name="template"/> as its job, in <paramref name="state"/>.
    /// </summary>
    private static async Task CloneStartedAsync(TestDatabase db, JobId template, int count, string name, JobState state)
    {
        var started = (int)RecurringOccurrenceState.Started;
        var enqueueOrder = state == JobState.Enqueued ? "nextval('bellhop.enqueue_order')" : "NULL";
        await db.ExecuteAsync(FormattableString.Invariant(
            $"""
            WITH o AS (
                INSERT INTO bellhop.recurring_occurrences (name, state, scheduled_for)
                SELECT {name}, {started}, now() - g * interval '1 minute' FROM generate_series(1, {count}) AS g
                RETURNING id
            )
            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, attempt,
                max_attempts, retry_delay_ticks, timeout_ticks, parameters, occurrence_id)
            SELECT t.name, t.queue, t.priority, {(int)state}, t.payload, now(), now(), {enqueueOrder}, {(state == JobState.Enqueued ? 0 : 1)},
                t.max_attempts, t.retry_delay_ticks, t.timeout_ticks, t.parameters, o.id
            FROM o, bellhop.jobs AS t
            WHERE t.id = {PostgresJobs.Number(template)};
            UPDATE bellhop.recurring_occurrences AS r SET job_id = j.id
            FROM bellhop.jobs AS j
            WHERE j.occurrence_id = r.id AND r.job_id IS NULL AND r.state = {started};
            ANALYZE bellhop.jobs;
            ANALYZE bellhop.recurring_occurrences;
            """));
    }

    private static void Report(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);
}
