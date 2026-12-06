using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// A promotion pass of a namespace with nothing scheduled costs the same whatever another namespace has scheduled further
/// ahead: with 60,000 of namespace b's jobs and retries due hours later, the promotion statement of namespace a reads as
/// many buffers as with 2,000. The indexes of due times are shared by every namespace, so only the look-ahead's end keeps
/// the next due read from walking b's entries. The plan runs in a transaction that is rolled back, since the statement
/// writes. Seeding the jobs loads the server, so the class runs with the measurements.
/// </summary>
[Collection(Measurements.Name)]
public sealed class PromotionCostTests(PostgresServer server)
{
    private const int _smallBacklog = 2_000;
    private const int _largeBacklog = 60_000;

    // The statement descends the two indexes of due times for the due jobs and again for the next due time; between the
    // two backlogs an index can gain a level, one buffer more per descent. Ten covers that, far below what a read of b's
    // entries adds (a heap fetch for each of tens of thousands of them).
    private const long _slack = 10;

    private static readonly StoreSql _sql = new("bellhop");

    private static readonly TimeSpan _lookAhead = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-10")]
    [Trait("Req", "NFR-6")]
    [Trait("Req", "TECH-37")]
    public async Task APromotionPass_NextToAnotherNamespaces60000FutureJobs_ReadsAsManyBuffersAsNextTo2000()
    {
        var small = await MeasureAsync(_smallBacklog);
        var large = await MeasureAsync(_largeBacklog);

        var report = string.Create(
            CultureInfo.InvariantCulture,
            $"{nameof(StoreSql.PromoteDueJobs)}: {small.Buffers} buffers at {_smallBacklog}, {large.Buffers} at {_largeBacklog}{Environment.NewLine}"
            + $"At {_smallBacklog}:{Environment.NewLine}{small.Describe()}At {_largeBacklog}:{Environment.NewLine}{large.Describe()}");
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        large.Buffers.Should().BeLessThanOrEqualTo(small.Buffers + _slack, "a pass of a reads no entry of b's whatever b holds:{0}{1}", Environment.NewLine, report);
    }

    /// <summary>
    /// Seeds a database with <paramref name="backlog"/> jobs of namespace b, one in ten waiting for a retry, the rest
    /// scheduled, all due an hour or more ahead, and none of namespace a; checks through the store that b sees them and a
    /// sees none, then explains with ANALYZE and BUFFERS the promotion statement as a's store runs it.
    /// </summary>
    private async Task<QueryPlan> MeasureAsync(int backlog)
    {
        await using var db = await server.CreateDatabaseAsync();
        var migrating = await db.CreateMigratedStoreAsync();
        await migrating.DisposeAsync();

        await db.ExecuteAsync(FormattableString.Invariant(
            $"""
            ALTER TABLE bellhop.jobs SET (autovacuum_enabled = off);
            ALTER TABLE bellhop.job_transitions SET (autovacuum_enabled = off);
            INSERT INTO bellhop.jobs (namespace, name, queue, priority, state, payload, created_at, scheduled_at, retry_at, attempt, max_attempts, retry_delay_ticks, timeout_ticks)
            SELECT 'b', 'PlainJob', 'default', 0,
                CASE WHEN g % 10 = 0 THEN {(int)JobState.Failed} ELSE {(int)JobState.Scheduled} END, '{"{}"}', now(),
                CASE WHEN g % 10 = 0 THEN NULL ELSE now() + interval '1 hour' + g * interval '100 milliseconds' END,
                CASE WHEN g % 10 = 0 THEN now() + interval '1 hour' + g * interval '100 milliseconds' END,
                CASE WHEN g % 10 = 0 THEN 1 ELSE 0 END, 5, ARRAY[]::bigint[], 0
            FROM generate_series(1, {backlog}) AS g;
            """));
        await db.ExecuteAsync("VACUUM (ANALYZE) bellhop.jobs, bellhop.job_transitions");

        await using (var b = db.CreateStore(namespaceName: "b"))
        {
            (await b.PromoteDueJobsAsync(1, TimeSpan.FromHours(2), "node-b", Ct)).NextDueIn
                .Should().BeGreaterThan(TimeSpan.FromMinutes(59)).And.BeLessThanOrEqualTo(TimeSpan.FromHours(1) + TimeSpan.FromMilliseconds(100), "b's jobs are in the store");
        }

        await using (var a = db.CreateStore(namespaceName: "a"))
        {
            var promotion = await a.PromoteDueJobsAsync(1000, _lookAhead, "node-a", Ct);
            (promotion.Promoted.Count, promotion.NextDueIn).Should().Be((0, (TimeSpan?)null), "a has no job");
        }

        await using var connection = await db.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var plan = await QueryPlan.ExplainAsync(
            connection,
            _sql.PromoteDueJobs,
            "ANALYZE, BUFFERS",
            p =>
            {
                p.AddWithValue("max_count", NpgsqlDbType.Integer, 1000);
                p.AddWithValue("look_ahead", NpgsqlDbType.Interval, _lookAhead);
                p.AddWithValue("node", NpgsqlDbType.Text, "node-a");
                p.AddWithValue("channel", NpgsqlDbType.Text, "bellhop");
                p.AddWithValue("namespace", NpgsqlDbType.Text, "a");
            },
            transaction);
        await transaction.RollbackAsync(Ct);
        plan.ActualRows.Should().Be(1, "the statement returns only the row that carries the next due time: {0}", plan.Describe());
        return plan;
    }
}
