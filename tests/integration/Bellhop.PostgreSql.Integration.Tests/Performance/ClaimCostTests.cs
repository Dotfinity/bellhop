using System.Globalization;
using System.Text;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// The claim's and the completion's cost per job does not grow with the backlog: every statement a claim and a
/// completion run reads as many buffers with 60,000 jobs enqueued as with 2,000, over several queues and priorities.
/// A claim tries its queues in order, each by one ordered seek of its waiting jobs, and locks only the job it takes.
/// The plans run in transactions that are rolled back, since the statements write. Seeding the backlog loads the
/// server, so the class runs with the measurements.
/// </summary>
[Collection(Measurements.Name)]
public sealed class ClaimCostTests(PostgresServer server)
{
    private const int _smallBacklog = 2_000;
    private const int _largeBacklog = 60_000;

    // Each statement's UPDATE or INSERT adds an entry to every index of jobs or job_transitions that covers the row, and
    // each seek or probe descends an index; between the two backlogs a larger index can gain a level, one buffer more
    // per index it descends. Ten covers that for the indexes a claim and a completion touch, and is far below the
    // growth of a statement that reads the backlog (about 1,450 more for a claim that sorts its first queue).
    private const long _slack = 10;

    private static readonly StoreSql _sql = new("bellhop");
    private static readonly string[] _queues = ["q1", "q2", "q3"];
    private static readonly string[] _names = ["PlainJob"];
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-7")]
    [Trait("Req", "TECH-37")]
    public async Task ClaimingAndCompletingAJob_With60000JobsEnqueued_ReadsAsManyBuffersAsWith2000()
    {
        var small = await MeasureAsync(_smallBacklog);
        var large = await MeasureAsync(_largeBacklog);

        var report = new StringBuilder();
        var grown = new List<string>();
        foreach (var (name, plan) in small)
        {
            var (before, after) = (plan.Buffers, large[name].Buffers);
            report.AppendLine(CultureInfo.InvariantCulture, $"{name}: {before} buffers at {_smallBacklog}, {after} at {_largeBacklog}");
            if (after > before + _slack)
            {
                grown.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{name} read {before} buffers at {_smallBacklog} enqueued jobs and {after} at {_largeBacklog}.{Environment.NewLine}"
                    + $"At {_smallBacklog}:{Environment.NewLine}{plan.Describe()}At {_largeBacklog}:{Environment.NewLine}{large[name].Describe()}"));
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        string.Join(Environment.NewLine, grown).Should().BeEmpty("a claim and a completion read the same few pages of indexes whatever the backlog:{0}{1}", Environment.NewLine, report);
    }

    [Theory]
    [InlineData(nameof(StoreSql.ClaimUnthrottledJob))]
    [InlineData(nameof(StoreSql.ClaimJob))]
    [Trait("Req", "NFR-7")]
    [Trait("Req", "TECH-37")]
    public async Task AClaimThatPassesOverAnEmptyQueue_LocksOnlyTheJobItClaims_NotOneOfEachLaterQueue(string statement)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var first = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "q2"), "client", Ct)).JobId;
        for (var i = 0; i < 2; i++)
        {
            await store.CreateJobAsync(new NewJob("PlainJob", "{}", "q2"), "client", Ct);
            await store.CreateJobAsync(new NewJob("PlainJob", "{}", "q3"), "client", Ct);
        }

        await using var claiming = await db.OpenAsync();
        await using var transaction = await claiming.BeginTransactionAsync(Ct);
        long? claimed;
        await using (var claim = new NpgsqlCommand(statement == nameof(StoreSql.ClaimJob) ? _sql.ClaimJob : _sql.ClaimUnthrottledJob, claiming, transaction))
        {
            ClaimParameters(claim.Parameters);
            claim.Parameters.AddWithValue("namespace", NpgsqlDbType.Text, StoreNamespace.Default);
            await using var reader = await claim.ExecuteReaderAsync(Ct);
            (await reader.ReadAsync(Ct)).Should().BeTrue();
            claimed = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        }

        var enqueued = await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Enqueued}");
        var unlocked = await db.ScalarAsync<long>(
            $"SELECT count(*) FROM (SELECT id FROM bellhop.jobs WHERE state = {(int)JobState.Enqueued} FOR UPDATE SKIP LOCKED) AS free");
        await transaction.RollbackAsync(Ct);

        claimed.Should().Be(long.Parse(first.Value, CultureInfo.InvariantCulture), "q1 has no job, so the claim takes q2's first");
        (enqueued - unlocked).Should().Be(1, "the claim locks the job it takes, and no job of q3, which it never reaches");
    }

    /// <summary>
    /// Seeds a database with <paramref name="backlog"/> enqueued jobs over three queues and three priorities, claims and
    /// completes 20 of them through the store, then explains with ANALYZE and BUFFERS each statement of a claim and of a
    /// completion, by name.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, QueryPlan>> MeasureAsync(int backlog)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await SeedAsync(db, backlog);
        var claim = new JobClaim("node-a", _queues, _names, _lease);
        for (var i = 0; i < 20; i++)
        {
            var warm = await store.ClaimJobAsync(claim, Ct);
            warm.Should().NotBeNull();
            (await store.EndRunAsync(warm!.Job.Id, warm.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        }

        var plans = new Dictionary<string, QueryPlan>(StringComparer.Ordinal);
        await using var connection = await db.OpenAsync();
        foreach (var (name, sql) in new[]
        {
            (nameof(StoreSql.HasClaimableJob), _sql.HasClaimableJob),
            (nameof(StoreSql.TakeConcurrencyLimitsIfLimited), _sql.TakeConcurrencyLimitsIfLimited),
            (nameof(StoreSql.ClaimUnthrottledJob), _sql.ClaimUnthrottledJob),
            (nameof(StoreSql.ClaimJob), _sql.ClaimJob),
        })
        {
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            plans[name] = await QueryPlan.ExplainAsync(connection, sql, "ANALYZE, BUFFERS", ClaimParameters, transaction);
            await transaction.RollbackAsync(Ct);
        }

        foreach (var name in new[] { nameof(StoreSql.ClaimUnthrottledJob), nameof(StoreSql.ClaimJob) })
        {
            UpdatedRows(plans[name]).Should().Be(1, "{0} claims a job at a backlog of {1}: {2}", name, backlog, plans[name].Describe());
        }

        var claimed = await store.ClaimJobAsync(claim, Ct);
        claimed.Should().NotBeNull();
        var id = long.Parse(claimed!.Job.Id.Value, CultureInfo.InvariantCulture);
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            // In the order and with the parameters of the store's completion batch.
            plans[nameof(StoreSql.MarkJobSucceeded)] = await QueryPlan.ExplainAsync(
                connection,
                _sql.MarkJobSucceeded,
                "ANALYZE, BUFFERS",
                p =>
                {
                    p.AddWithValue("id", NpgsqlDbType.Bigint, id);
                    p.AddWithValue("lease_token", NpgsqlDbType.Text, claimed.LeaseToken);
                    p.AddWithValue("node", NpgsqlDbType.Text, "node-a");
                    p.AddWithValue("parameter_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, DBNull.Value);
                    p.AddWithValue("parameter_values", NpgsqlDbType.Array | NpgsqlDbType.Text, DBNull.Value);
                },
                transaction);
            UpdatedRows(plans[nameof(StoreSql.MarkJobSucceeded)]).Should().Be(1, "the claimed job is marked succeeded");
            foreach (var (name, sql) in new[]
            {
                (nameof(StoreSql.ResolveContinuations), _sql.ResolveContinuations),
                (nameof(StoreSql.LockMemberBatches), _sql.LockMemberBatches),
                (nameof(StoreSql.MoveMemberBatches), _sql.MoveMemberBatches),
            })
            {
                plans[name] = await QueryPlan.ExplainAsync(
                    connection,
                    sql,
                    "ANALYZE, BUFFERS",
                    p =>
                    {
                        p.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, new[] { id });
                        p.AddWithValue("node", NpgsqlDbType.Text, "node-a");
                        p.AddWithValue("channel", NpgsqlDbType.Text, "bellhop");
                    },
                    transaction);
            }

            await transaction.RollbackAsync(Ct);
        }

        return plans;
    }

    /// <summary>
    /// Enqueued jobs spread over q1 to q3 and priorities 0, 5 and 10, each with its creation's transition. Autovacuum is
    /// off for the two tables, so the pages the measured statements read do not depend on when it runs; the seed is
    /// vacuumed and analyzed once, as a backlog that has waited a while is.
    /// </summary>
    private static async Task SeedAsync(TestDatabase db, int backlog)
    {
        await db.ExecuteAsync(FormattableString.Invariant(
            $"""
            ALTER TABLE bellhop.jobs SET (autovacuum_enabled = off);
            ALTER TABLE bellhop.job_transitions SET (autovacuum_enabled = off);
            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts, retry_delay_ticks, timeout_ticks)
            SELECT 'PlainJob', 'q' || (1 + g % 3), (g / 3 % 3) * 5, {(int)JobState.Enqueued}, '{"{}"}', now(), now(), nextval('bellhop.enqueue_order'),
                5, ARRAY[]::bigint[], 0
            FROM generate_series(1, {backlog}) AS g;
            INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason)
            SELECT id, NULL, state, created_at, 'seed', 0 FROM bellhop.jobs;
            """));
        await db.ExecuteAsync("VACUUM (ANALYZE) bellhop.jobs, bellhop.job_transitions");
    }

    /// <summary>The parameters the store gives the claim's statements, for a node without a LongRunning limit.</summary>
    private static void ClaimParameters(NpgsqlParameterCollection p)
    {
        p.AddWithValue("queues", NpgsqlDbType.Array | NpgsqlDbType.Text, _queues);
        p.AddWithValue("names", NpgsqlDbType.Array | NpgsqlDbType.Text, _names);
        p.AddWithValue("node", NpgsqlDbType.Text, "node-a");
        p.AddWithValue("lease", NpgsqlDbType.Interval, _lease);
        p.AddWithValue("limits_key", NpgsqlDbType.Bigint, 1L);
        p.AddWithValue("long_running_limit", NpgsqlDbType.Integer, DBNull.Value);
    }

    /// <summary>The rows the plan's UPDATE of jobs wrote.</summary>
    private static double UpdatedRows(QueryPlan plan) =>
        plan.Nodes
            .Where(n => QueryPlan.Text(n, "Node Type") == "ModifyTable" && QueryPlan.Text(n, "Operation") == "Update" && QueryPlan.Text(n, "Relation Name") == "jobs")
            .Sum(n => n.GetProperty("Actual Rows").GetDouble());
}
