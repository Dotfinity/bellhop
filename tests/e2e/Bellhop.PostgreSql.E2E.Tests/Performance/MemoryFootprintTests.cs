using System.Diagnostics;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// A worker node's memory with the same 10 jobs in flight and 1,000 or 1,000,000 jobs stored: once as finished history
/// within retention and once as a backlog of enqueued jobs. Memory is the node process's GC heap after full blocking
/// compacting collections, the median of several samples once the node's duties have each run and its held jobs'
/// leases have been renewed; the working set is reported, not asserted. Each run is a fresh database and a fresh node
/// process.
/// </summary>
[Collection(Measurements.Name)]
public sealed class MemoryFootprintTests(PostgresServer server)
{
    private const int _inFlight = 10;
    private const int _samples = 5;
    private const string _heldJobName = "measured-held";

    // Each pooled connection holds about 35 KB of buffers, and how many the pool opens depends on how the duties and
    // the lease renewals happen to overlap, up to 11 in one run and 5 in another. The cap makes every run's pool about
    // the same, so the runs compare the jobs stored rather than the pool's high-water mark.
    private const int _maxPoolSize = 6;

    // Well below what memory proportional to stored jobs costs (999,000 more jobs at even 1 byte each is ~1 MB), and
    // over three times the largest difference measured between two node processes' medians (72 KB).
    private const long _tolerance = 256 * 1024;

    private static readonly StoreSql _sql = new("bellhop");
    private static readonly TimeSpan _pollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _heldTimeout = TimeSpan.FromDays(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-13")]
    public async Task ANodesHeap_DoesNotGrowWithTheJobsStored_OnlyWithTheJobsInFlight()
    {
        var baseline = await RunAsync("baseline: 10 enqueued + 990 succeeded", enqueued: _inFlight, succeeded: 1_000 - _inFlight);
        var history = await RunAsync("history: 10 enqueued + 999,990 succeeded", enqueued: _inFlight, succeeded: 1_000_000 - _inFlight);
        var backlog = await RunAsync("backlog: 1,000,000 enqueued", enqueued: 1_000_000, succeeded: 0);

        var sessions = FormattableString.Invariant(
            $"server sessions of the node: baseline {baseline.Sessions}, history {history.Sessions}, backlog {backlog.Sessions}");
        if (baseline.Sessions != history.Sessions || baseline.Sessions != backlog.Sessions)
        {
            sessions += "; they differ, and each pooled connection holds about 35 KB of the heap";
        }

        Report(FormattableString.Invariant(
            $"History - baseline: {Kb(history.Heap - baseline.Heap)}; backlog - baseline: {Kb(backlog.Heap - baseline.Heap)}; tolerance {Kb(_tolerance)}; {sessions}."));
        history.Heap.Should().BeLessThanOrEqualTo(baseline.Heap + _tolerance, $"finished jobs within retention take no memory in the node ({sessions})");
        backlog.Heap.Should().BeLessThanOrEqualTo(baseline.Heap + _tolerance, $"enqueued jobs waiting in the store take no memory in the node ({sessions})");
    }

    /// <returns>The median of the node's heap samples, in bytes, and the node's sessions at the server when they were taken.</returns>
    private async Task<(long Heap, long Sessions)> RunAsync(string shape, int enqueued, int succeeded)
    {
        await using var db = await server.CreateDatabaseAsync();
        var statistics = await StatementStatistics.IsAvailableAsync(db);
        var seeding = Stopwatch.StartNew();
        await using (var store = await db.CreateMigratedStoreAsync())
        {
            await SeedAsync(db, store, enqueued, succeeded);
        }

        seeding.Stop();
        var role = await StatementStatistics.CreateLoginRoleAsync(db, "memory");
        try
        {
            await using var node = await MeasuredNodeProcess.StartAsync(
                new NpgsqlConnectionStringBuilder(StatementStatistics.ConnectionStringOf(db, role)) { MaxPoolSize = _maxPoolSize }.ConnectionString,
                $"--Bellhop:Worker:Concurrency={_inFlight}",
                "--Bellhop:ShutdownTimeout=00:00:01");
            await Polling.UntilAsync(async () => await node.RunningAsync() == _inFlight, $"the node holds {_inFlight} jobs", TimeSpan.FromSeconds(60));

            // Steady state: every duty has run with the jobs stored, and the leases of the held jobs have been renewed,
            // which takes the connection pool to the size it keeps.
            if (statistics)
            {
                await Polling.UntilAsync(
                    async () => (await StatementStatistics.ReadAsync(db, role)).Where(s => StatementStatistics.IsStatement(s.Query, _sql.RenewLease)).Sum(s => s.Calls) >= _inFlight,
                    "the node renewed the lease of every held job",
                    TimeSpan.FromSeconds(90));
                await Task.Delay(_pollInterval * 2, Ct);
            }
            else
            {
                await Task.Delay(TimeSpan.FromSeconds(30), Ct);
            }

            var sessions = await db.ScalarAsync<long>($"SELECT count(*) FROM pg_stat_activity WHERE usename = '{role}'");
            var samples = new List<(long Heap, long WorkingSet)>();
            for (var i = 0; i < _samples; i++)
            {
                samples.Add(await node.HeapAsync());
                await Task.Delay(_pollInterval, Ct);
            }

            var running = await node.RunningAsync();
            var statements = statistics ? await StatementStatistics.ReadAsync(db, role) : [];
            var exitCode = await node.StopAsync();

            var heaps = samples.Select(s => s.Heap).Order().ToList();
            var median = heaps[_samples / 2];
            Report(string.Create(
                CultureInfo.InvariantCulture,
                $"{shape}: seeded in {seeding.Elapsed.TotalSeconds:F1} s; heap median {Kb(median)}, spread {Kb(heaps[^1] - heaps[0])} " +
                $"({string.Join(", ", samples.Select(s => Kb(s.Heap)))}); working set median {Kb(samples.Select(s => s.WorkingSet).Order().ElementAt(_samples / 2))}; {sessions} sessions at the server."));
            foreach (var (query, calls, total) in statements.Where(s => s.TotalMilliseconds / s.Calls >= 5).OrderByDescending(s => s.TotalMilliseconds))
            {
                Report(FormattableString.Invariant($"  slow: {calls,4} x {total / calls,9:F1} ms  {StatementStatistics.OneLine(query)}"));
            }

            running.Should().Be(_inFlight, "the node held its jobs for the whole run");
            exitCode.Should().Be(0, "the node stops cleanly when asked");
            return (median, sessions);
        }
        finally
        {
            await StatementStatistics.DropRoleAsync(db, role);
        }
    }

    /// <summary>
    /// Stores one job of each state through the store, as a node would, and clones its row in SQL for the rest:
    /// enqueued jobs in enqueue order, and succeeded jobs created over the last day, inside retention.
    /// </summary>
    private static async Task SeedAsync(TestDatabase db, PostgreSqlJobStore store, int enqueued, int succeeded)
    {
        var job = new NewJob(_heldJobName, "{}", "default", timeout: _heldTimeout);
        if (succeeded > 0)
        {
            var finished = (await store.CreateJobAsync(job, null, "seeder", Ct)).JobId;
            var claimed = await store.ClaimJobAsync(new JobClaim("seeder", ["default"], [_heldJobName], TimeSpan.FromMinutes(1)), Ct);
            claimed!.Job.Id.Should().Be(finished);
            (await store.EndRunAsync(finished, claimed.LeaseToken, "seeder", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
            await CloneAsync(db, finished, succeeded - 1, createdAt: "now() - (g % 1440) * interval '1 minute'", enqueueOrder: "t.enqueue_order");
        }

        var waiting = (await store.CreateJobAsync(job, null, "seeder", Ct)).JobId;
        await CloneAsync(db, waiting, enqueued - 1, createdAt: "now()", enqueueOrder: "nextval('bellhop.enqueue_order')");
        await db.ExecuteAsync("ANALYZE bellhop.jobs");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(enqueued + succeeded);
    }

    private static Task CloneAsync(TestDatabase db, JobId template, int count, string createdAt, string enqueueOrder) =>
        db.ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"""
            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, scheduled_at, retry_at, enqueued_at,
                enqueue_order, attempt, max_attempts, retry_delay_ticks, timeout_ticks, lease_owner, lease_token,
                lease_expires_at, parent_id, trace_parent, trace_state, parameters, cancel_requested, unique_key, occurrence_id)
            SELECT t.name, t.queue, t.priority, t.state, t.payload, {createdAt}, t.scheduled_at, t.retry_at, {createdAt},
                {enqueueOrder}, t.attempt, t.max_attempts, t.retry_delay_ticks, t.timeout_ticks, t.lease_owner, t.lease_token,
                t.lease_expires_at, t.parent_id, t.trace_parent, t.trace_state, t.parameters, t.cancel_requested, t.unique_key, t.occurrence_id
            FROM bellhop.jobs AS t, generate_series(1, {count}) AS g
            WHERE t.id = {PostgresJobs.Number(template)}
            """));

    private static string Kb(long bytes) => FormattableString.Invariant($"{bytes / 1024.0:F1} KB");

    private static void Report(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);
}
