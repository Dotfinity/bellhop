using System.Globalization;
using Bellhop.PostgreSql.Storage;
using Bellhop.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// The due recurring jobs among 100,000 definitions of 25,000 tenants in one store, next due one second apart over
/// about 28 hours from an hour after the seeding: the store finds them with one statement per trigger pass, which reads the NextRunAt index as a range
/// whether none or some are due. Statements are counted at the server with pg_stat_statements, each node connecting as
/// a login role of its own, and compared with the due reads the node made. A starting node reads every definition
/// several times, seconds of server time at this size, so the class runs with the measurements, after the parallel tests.
/// </summary>
[Collection(Measurements.Name)]
public sealed class RecurringScaleTests(PostgresServer server)
{
    private const int _definitions = 100_000;
    private const int _due = 100;
    private const int _passes = 5;
    private const string _template = "tenant-00000/report";

    private static readonly StoreSql _sql = new("bellhop");

    // Spread over the whole table, so the due rows are not all on the first pages.
    private static readonly string[] _dueNames =
        [.. Enumerable.Range(0, _due).Select(i => string.Create(CultureInfo.InvariantCulture, $"tenant-{i * 250:D5}/report"))];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-14")]
    [Trait("Req", "TECH-45")]
    public async Task TheDueQuery_ReadsTheNextRunIndexAsARange_WhetherNoneOrSomeAreDue()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await SeedAsync(db, store);
        await using var connection = await db.OpenAsync();

        var none = await QueryPlan.ExplainAsync(connection, _sql.GetDueRecurringJobs, "ANALYZE, BUFFERS", BatchSize);
        await MakeDueAsync(db);
        var some = await QueryPlan.ExplainAsync(connection, _sql.GetDueRecurringJobs, "ANALYZE, BUFFERS", BatchSize);

        Report($"None due, {none.Buffers} buffers:\n{none.Describe()}");
        Report($"{_due} due, {some.Buffers} buffers:\n{some.Describe()}");
        foreach (var plan in new[] { none, some })
        {
            ShouldReadTheNextRunIndexAsARange(plan);
        }

        none.ActualRows.Should().Be(0);
        none.Buffers.Should().BeLessThanOrEqualTo(10, "with nothing due the range is empty: the index's first pages, not the table's thousands");
        some.ActualRows.Should().Be(_due);
        some.Buffers.Should().BeLessThanOrEqualTo(_due * 2, "the range holds the due rows only: about one heap page each and a few index pages");

        // The plan a prepared statement settles on after its first runs, whatever the batch size.
        await using (var prepare = new NpgsqlCommand(
            $"SET plan_cache_mode = force_generic_plan; PREPARE due_read(integer, text) AS {_sql.GetDueRecurringJobs.Replace("@max_count", "$1", StringComparison.Ordinal).Replace("@namespace", "$2", StringComparison.Ordinal)}",
            connection))
        {
            await prepare.ExecuteNonQueryAsync(Ct);
        }

        var generic = await QueryPlan.ExplainAsync(connection, $"EXECUTE due_read({RecurringTrigger.BatchSize}, 'default')", "ANALYZE, BUFFERS");
        Report($"Generic plan, {generic.Buffers} buffers:\n{generic.Describe()}");
        ShouldReadTheNextRunIndexAsARange(generic);
        generic.ActualRows.Should().Be(_due);

        // Not a poll: what each heartbeat's reconciliation pass costs the server, as it reads every definition.
        var full = await QueryPlan.ExplainAsync(connection, _sql.GetRecurringJobs, "ANALYZE, BUFFERS", p =>
            p.Add(new NpgsqlParameter("after", NpgsqlDbType.Text) { Value = DBNull.Value }));
        Report(FormattableString.Invariant($"Full read of every definition: {full.ExecutionMilliseconds:F1} ms, {full.Buffers} buffers:\n{full.Describe()}"));
    }

    [Fact]
    [Trait("Req", "NFR-14")]
    [Trait("Req", "TECH-45")]
    public async Task AWorkerNode_RunsOneDueQueryPerTriggerPass_With100000Definitions()
    {
        await using var db = await server.CreateDatabaseAsync();
        await StatementStatistics.RequireAsync(db);
        await using (var seeding = await db.CreateMigratedStoreAsync())
        {
            await SeedAsync(db, seeding);
        }

        var role = await StatementStatistics.CreateLoginRoleAsync(db, "recurring");
        try
        {
            await using var store = StoreOf(db, role);
            var (node, trigger) = await StartIdleAsync(db, store);
            await using var disposing = node;
            var evictions = await StatementStatistics.ResetAsync(db, role);
            var dueBefore = node.Store.DueReads;
            var fullBefore = node.Store.RecurringReads;

            for (var pass = 0; pass < _passes; pass++)
            {
                await RunPassAsync(node, trigger);
            }

            var reads = node.Store.DueReads - dueBefore;
            var counted = await SettledAsync(db, role, evictions, () => reads);

            Report($"{_passes} trigger passes over {_definitions} definitions: the node read the due jobs {reads} times, the server ran:");
            ReportRecurringStatements(counted);
            reads.Should().Be(_passes, "each pass reads the due jobs once");
            Calls(counted, _sql.GetDueRecurringJobs).Should().Be(_passes, "each due read is one statement at the server");
            Calls(counted, _sql.GetRecurringJobs).Should().Be(0, "a trigger pass never reads every definition");
            (node.Store.RecurringReads - fullBefore).Should().Be(0);
        }
        finally
        {
            await StatementStatistics.DropRoleAsync(db, role);
        }
    }

    [Fact]
    [Trait("Req", "NFR-14")]
    [Trait("Req", "TECH-45")]
    public async Task TwoWorkerNodes_EachRunOneDueQueryPerTriggerPass_With100000Definitions()
    {
        await using var db = await server.CreateDatabaseAsync();
        await StatementStatistics.RequireAsync(db);
        await using (var seeding = await db.CreateMigratedStoreAsync())
        {
            await SeedAsync(db, seeding);
        }

        string[] roles = [await StatementStatistics.CreateLoginRoleAsync(db, "recurring"), await StatementStatistics.CreateLoginRoleAsync(db, "recurring")];
        try
        {
            await using var storeA = StoreOf(db, roles[0]);
            await using var storeB = StoreOf(db, roles[1]);
            var a = await StartIdleAsync(db, storeA);
            await using var disposingA = a.Node;
            var b = await StartIdleAsync(db, storeB);
            await using var disposingB = b.Node;
            (JobNode Node, TriggerWaitClock Trigger)[] nodes = [a, b];
            var evictions = new List<long>();
            foreach (var role in roles)
            {
                evictions.Add(await StatementStatistics.ResetAsync(db, role));
            }

            var before = nodes.Select(n => n.Node.Store.DueReads).ToArray();
            for (var pass = 0; pass < _passes; pass++)
            {
                foreach (var (node, trigger) in nodes)
                {
                    await RunPassAsync(node, trigger);
                }
            }

            for (var i = 0; i < nodes.Length; i++)
            {
                var reads = nodes[i].Node.Store.DueReads - before[i];
                var counted = await SettledAsync(db, roles[i], evictions[i], () => reads);
                Report($"Node {i + 1} of 2 read the due jobs {reads} times; the server ran:");
                ReportRecurringStatements(counted);
                reads.Should().Be(_passes, $"each pass of node {i + 1} reads the due jobs once");
                Calls(counted, _sql.GetDueRecurringJobs).Should().Be(_passes, $"each due read of node {i + 1} is one statement at the server");
            }
        }
        finally
        {
            foreach (var role in roles)
            {
                await StatementStatistics.DropRoleAsync(db, role);
            }
        }
    }

    [Fact]
    [Trait("Req", "NFR-14")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "REQ-216")]
    public async Task OneTriggerPass_FindsTheDueDefinitionsWithOneQuery_AndTriggersEachOfThem()
    {
        await using var db = await server.CreateDatabaseAsync();
        await StatementStatistics.RequireAsync(db);
        await using (var seeding = await db.CreateMigratedStoreAsync())
        {
            await SeedAsync(db, seeding);
        }

        var role = await StatementStatistics.CreateLoginRoleAsync(db, "recurring");
        try
        {
            await using var store = StoreOf(db, role);
            var (node, trigger) = await StartIdleAsync(db, store);
            await using var disposing = node;
            await MakeDueAsync(db);
            var evictions = await StatementStatistics.ResetAsync(db, role);
            var before = node.Store.DueReads;

            // The duty waits again only once the pass has ended, its writes done and with no read again at once.
            await RunPassAsync(node, trigger);
            var counted = await SettledAsync(db, role, evictions, () => node.Store.DueReads - before);

            Report($"One pass with {_due} of {_definitions} definitions due; the server ran:");
            ReportRecurringStatements(counted);
            (node.Store.DueReads - before).Should().Be(1, "the pass found every due definition in one batch and lost no write, so it did not read again");
            Calls(counted, _sql.GetDueRecurringJobs).Should().Be(1, "the pass found all the due definitions with one statement");
            (await db.ScalarAsync<long>(DueNamesWhere("next_run_at > now()"))).Should().Be(_due, "each due definition was triggered and moved its next run on");
            (await db.ScalarAsync<long>(
                    $"SELECT count(DISTINCT name) FROM bellhop.recurring_occurrences WHERE name IN ({string.Join(", ", _dueNames.Select(n => $"'{n}'"))})"))
                .Should().Be(_due, "each trigger created its occurrence");
        }
        finally
        {
            await StatementStatistics.DropRoleAsync(db, role);
        }
    }

    private static void BatchSize(NpgsqlParameterCollection parameters) => parameters.AddWithValue("max_count", RecurringTrigger.BatchSize);

    private static void ShouldReadTheNextRunIndexAsARange(QueryPlan plan)
    {
        plan.Nodes.Select(n => QueryPlan.Text(n, "Node Type")).Should().NotContain("Seq Scan");
        var scan = plan.ScansOf("recurring_jobs").Should().ContainSingle().Subject;
        QueryPlan.Text(scan, "Node Type").Should().BeOneOf("Index Scan", "Index Only Scan");
        QueryPlan.Text(scan, "Index Name").Should().Be("recurring_jobs_next_run");
        QueryPlan.Text(scan, "Index Cond").Should().Contain("next_run_at <=", "the due rows are a range of the index, read from its start");
    }

    /// <summary>
    /// Stores one runtime recurring job of PlainJob through the manager, as an application would, and clones it in SQL to
    /// <see cref="_definitions"/> with names of four jobs per tenant, each next due a second after the one before, from an
    /// hour on, so none comes due while the test runs unless it makes it due.
    /// Runtime jobs are never orphaned by reconciliation, so every definition stays Active.
    /// </summary>
    private static async Task SeedAsync(TestDatabase db, PostgreSqlJobStore store)
    {
        await using (var client = await JobNode.StartAsync(store, clock: await db.NowAsync()))
        {
            await client.Host.Services.GetRequiredService<IRecurringJobManager>().AddAsync(_template, "0 * * * *", new PlainJob("tenant", 1), ct: Ct);
        }

        await db.ExecuteAsync(
            $"""
            INSERT INTO bellhop.recurring_jobs (name, origin, state, state_before_orphan, job_name, schedule, time_mode, time_zone,
                misfire_policy, overlap_policy, orphan_policy, allow_runtime_override, payload, definition_hash, next_run_at,
                max_queued_occurrences, max_run_all_occurrences, version)
            SELECT format('tenant-%s/%s', lpad((g / 4)::text, 5, '0'), (ARRAY['report', 'sync', 'digest', 'cleanup'])[g % 4 + 1]),
                t.origin, t.state, t.state_before_orphan, t.job_name, t.schedule, t.time_mode, t.time_zone, t.misfire_policy,
                t.overlap_policy, t.orphan_policy, t.allow_runtime_override, t.payload, t.definition_hash, now() + interval '1 hour' + g * interval '1 second',
                t.max_queued_occurrences, t.max_run_all_occurrences, nextval('bellhop.recurring_versions')
            FROM bellhop.recurring_jobs AS t, generate_series(1, {_definitions - 1}) AS g
            WHERE t.name = '{_template}';
            UPDATE bellhop.recurring_jobs SET next_run_at = now() + interval '1 hour' WHERE name = '{_template}';
            """);
        await db.ExecuteAsync("ANALYZE bellhop.recurring_jobs");
        (await db.ScalarAsync<long>(
                $"SELECT count(*) FROM bellhop.recurring_jobs WHERE state = {(int)RecurringJobState.Active} AND origin = {(int)RecurringJobOrigin.Runtime} AND next_run_at > now()"))
            .Should().Be(_definitions, "every definition is Active and none is due yet");
    }

    private static Task MakeDueAsync(TestDatabase db) =>
        db.ExecuteAsync($"UPDATE bellhop.recurring_jobs SET next_run_at = now() - interval '30 seconds' WHERE {DueNamesIn()}");

    private static string DueNamesWhere(string condition) => $"SELECT count(*) FROM bellhop.recurring_jobs WHERE {DueNamesIn()} AND {condition}";

    private static string DueNamesIn() => $"name IN ({string.Join(", ", _dueNames.Select(n => $"'{n}'"))})";

    private static PostgreSqlJobStore StoreOf(TestDatabase db, string role) =>
        new(StatementStatistics.ConnectionStringOf(db, role), new PostgreSqlStoreOptions(), NullLoggerFactory.Instance);

    /// <summary>
    /// A heartbeat runs the reconciliation pass, which reads every definition. With an hour's lease and node loss the next
    /// one is 20 minutes away, far past the few PollIntervals a test moves the clock.
    /// </summary>
    private static Dictionary<string, string?> NoHeartbeatInTheWindow() => new()
    {
        ["Bellhop:LeaseDuration"] = "01:00:00",
        ["Bellhop:NodeLostAfter"] = "01:00:00",
    };

    /// <summary>
    /// A worker node that claims nothing, started and settled: its start-up reads, its first heartbeat pass and its first
    /// trigger pass are done, and the trigger duty waits for the clock, so nothing it counts is in flight until the test
    /// moves the clock.
    /// </summary>
    private static async Task<(JobNode Node, TriggerWaitClock Trigger)> StartIdleAsync(TestDatabase db, PostgreSqlJobStore store)
    {
        var time = new FakeTimeProvider(await db.NowAsync());
        var trigger = new TriggerWaitClock(time);
        var node = await JobNode.StartAsync(
            store,
            worker: true,
            claims: false,
            configuration: NoHeartbeatInTheWindow(),
            nodeClock: time,
            configure: bellhop => bellhop.Services.AddSingleton<TimeProvider>(trigger));
        try
        {
            await Eventually.Async(
                () => trigger.Waits >= 1 && node.Store.SweepCalls >= 1 && node.Store.RecurringReads >= 3,
                "the node ran its start-up reads, a heartbeat pass and a trigger pass",
                timeout: TimeSpan.FromSeconds(60));
        }
        catch
        {
            await node.DisposeAsync();
            throw;
        }

        return (node, trigger);
    }

    /// <summary>
    /// Moves the node's clock on by one PollInterval, which ends the trigger duty's wait, and waits until the pass that
    /// starts has ended and the duty waits again: exactly one pass.
    /// </summary>
    private static async Task RunPassAsync(JobNode node, TriggerWaitClock trigger)
    {
        var waits = trigger.Waits;
        node.Clock.Advance(node.PollInterval);
        await Eventually.Async(() => trigger.Waits > waits, "the trigger pass ended and the duty waits again", timeout: TimeSpan.FromSeconds(60));
    }

    /// <summary>The role's statements once the server has counted as many due statements as the node made due reads.</summary>
    private static async Task<IReadOnlyList<(string Query, long Calls, double TotalMilliseconds)>> SettledAsync(
        TestDatabase db, string role, long evictions, Func<int> dueReads)
    {
        await Polling.UntilAsync(
            async () => Calls(await StatementStatistics.ReadAsync(db, role, evictions), _sql.GetDueRecurringJobs) == dueReads(),
            "the server counted as many due statements as the node made due reads",
            TimeSpan.FromSeconds(15));
        return await StatementStatistics.ReadAsync(db, role, evictions);
    }

    private static long Calls(IReadOnlyList<(string Query, long Calls, double TotalMilliseconds)> statements, string sql) =>
        statements.Where(s => StatementStatistics.IsStatement(s.Query, sql)).Sum(s => s.Calls);

    private static void ReportRecurringStatements(IReadOnlyList<(string Query, long Calls, double TotalMilliseconds)> statements)
    {
        foreach (var (query, calls, total) in statements.Where(s => s.Query.Contains("recurring_jobs", StringComparison.Ordinal)).OrderByDescending(s => s.Calls))
        {
            var which = StatementStatistics.IsStatement(query, _sql.GetDueRecurringJobs) ? "due read"
                : StatementStatistics.IsStatement(query, _sql.GetRecurringJobs) ? "full read"
                : StatementStatistics.IsStatement(query, _sql.ReplaceRecurringJob) ? "write"
                : "other";
            Report(FormattableString.Invariant($"  {calls,4} x {total / calls,8:F3} ms  {which,-10}  {StatementStatistics.OneLine(query)}"));
        }
    }

    private static void Report(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);
}
