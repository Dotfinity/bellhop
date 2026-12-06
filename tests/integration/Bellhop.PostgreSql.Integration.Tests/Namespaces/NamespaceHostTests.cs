using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Schema;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using static Bellhop.PostgreSql.Tests.Namespaces.NamespaceApp;

namespace Bellhop.PostgreSql.Tests.Namespaces;

/// <summary>
/// Applications that share one PostgreSQL database and its one Bellhop schema under namespaces, as they would in
/// Program.cs: <c>UsePostgres</c> with <c>Bellhop:Namespace</c> set, each with a handler for the same job name on the
/// same queue. Each runs, schedules and reads its own namespace's jobs only, and the jobs table records each job's.
/// </summary>
public sealed class NamespaceHostTests(PostgresServer server)
{
    private const int _jobsPerApp = 25;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    public async Task TwoApplicationsOfTwoNodesEach_UnderNamespacesAAndB_EachRunOnlyTheJobsTheyEnqueued()
    {
        await using var db = await server.CreateDatabaseAsync();
        var now = await db.NowAsync();
        var (ranA, ranB) = (new NamespaceRecorder(), new NamespaceRecorder());
        var logs = new CapturingLoggerProvider();
        var hosts = new List<(string Namespace, IHost Host, FakeTimeProvider Clock)>();
        try
        {
            foreach (var (ns, recorder) in new[] { ("a", ranA), ("b", ranB), ("a", ranA), ("b", ranB) })
            {
                var clock = new FakeTimeProvider(now);
                var host = Build(db, ns, clock, recorder, logs: hosts.Count == 0 ? logs : null);
                hosts.Add((ns, host, clock));
                await host.StartAsync(Ct);
            }

            var enqueued = new Dictionary<string, List<JobId>>(StringComparer.Ordinal) { ["a"] = [], ["b"] = [] };
            for (var i = 1; i <= _jobsPerApp; i++)
            {
                foreach (var ns in new[] { "a", "b" })
                {
                    // Through each of the application's nodes in turn.
                    var host = hosts.Where(h => h.Namespace == ns).ElementAt(i % 2).Host;
                    enqueued[ns].Add((await Client(host).EnqueueAsync(new NamespacedJob(ns, i), ct: Ct)).JobId);
                }
            }

            await Eventually.Async(
                () => ranA.Ran.Count >= _jobsPerApp && ranB.Ran.Count >= _jobsPerApp,
                "both applications ran their jobs",
                () => hosts.ForEach(h => h.Clock.Advance(Poll)),
                TimeSpan.FromSeconds(60));
            // A node records a job's success after its handler returns, so the last one may still be Processing here.
            await Polling.UntilAsync(
                async () => await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Succeeded}") >= 2 * _jobsPerApp,
                "every job's success is recorded");

            foreach (var (ns, recorder) in new[] { ("a", ranA), ("b", ranB) })
            {
                recorder.Ran.Should().OnlyContain(r => r.App == ns, "{0}'s nodes run only the jobs {0} enqueued", ns);
                recorder.Ran.Select(r => r.Number).Should().BeEquivalentTo(Enumerable.Range(1, _jobsPerApp), "each of {0}'s jobs ran once", ns);
                recorder.Ran.Select(r => r.Id).Should().BeEquivalentTo(enqueued[ns], "{0}'s nodes ran the jobs by the ids {0}'s clients got", ns);
                (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE namespace = '{ns}' AND state = {(int)JobState.Succeeded}"))
                    .Should().Be(_jobsPerApp, "the jobs table records {0} on each of {0}'s jobs", ns);
                (await db.ScalarAsync<long>(
                        $"SELECT count(*) FROM bellhop.job_transitions AS t JOIN bellhop.jobs AS j ON j.id = t.job_id " +
                        $"WHERE j.namespace = '{ns}' AND t.reason = {(int)JobTransitionReason.Claimed}"))
                    .Should().Be(_jobsPerApp, "{0}'s jobs were claimed once each", ns);
            }

            enqueued["a"].Should().NotIntersectWith(enqueued["b"], "job ids are unique across the namespaces of a store");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(2 * _jobsPerApp, "no job was written in the default namespace");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.nodes WHERE namespace IS DISTINCT FROM 'a' AND namespace IS DISTINCT FROM 'b'"))
                .Should().Be(0, "each node records its namespace with its heartbeat");
            logs.Entries.Where(e => e.EventId.Name == "NodeRunning").Should().ContainSingle()
                .Which.Message.Should().Contain($"Store: PostgreSqlJobStore, namespace a, schema version {EmbeddedMigrations.ExpectedVersion}");
        }
        finally
        {
            foreach (var (_, host, _) in hosts)
            {
                await StopAsync(host);
            }
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-37")]
    public async Task WithNoNodeOfBRunning_ANodeOfAPollingIdle_ClaimsNoneOfBsWaitingJobs_AndTheyRunOnceANodeOfBStarts()
    {
        await using var db = await server.CreateDatabaseAsync();
        var now = await db.NowAsync();
        var (ranA, ranB) = (new NamespaceRecorder(), new NamespaceRecorder());
        var waiting = new List<JobId>();
        using (var enqueuer = Build(db, "b", new FakeTimeProvider(now), ranB, worker: false))
        {
            await enqueuer.StartAsync(Ct);
            for (var i = 1; i <= 5; i++)
            {
                waiting.Add((await Client(enqueuer).EnqueueAsync(new NamespacedJob("b", i), ct: Ct)).JobId);
            }

            await enqueuer.StopAsync(Ct);
        }

        var clockA = new ClaimWaitClock(new FakeTimeProvider(now), Poll);
        var a = Build(db, "a", clockA, ranA);
        try
        {
            await a.StartAsync(Ct);
            await Eventually.Async(() => clockA.Waits >= 1, "A's claim loop found no job and waits to poll");
            for (var poll = 0; poll < 10; poll++)
            {
                var waits = clockA.Waits;
                clockA.Fake.Advance(Poll);
                await Eventually.Async(() => clockA.Waits > waits, "A polled again and found no job");
            }

            ranA.Ran.Should().BeEmpty("no job of a exists, and A's polls return none of b's");
            await using (var b = db.CreateStore(namespaceName: "b"))
            {
                foreach (var id in waiting)
                {
                    var job = (await b.GetJobAsync(id, Ct))!;
                    (job.State, job.Attempt, job.LeaseOwner).Should().Be((JobState.Enqueued, 0, (string?)null), "b's job {0} waits unclaimed", id);
                }
            }

            (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.job_transitions WHERE reason = {(int)JobTransitionReason.Claimed}")).Should().Be(0);
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs WHERE namespace <> 'b'")).Should().Be(0);

            var clockB = new FakeTimeProvider(now);
            var nodeOfB = Build(db, "b", clockB, ranB);
            try
            {
                await nodeOfB.StartAsync(Ct);
                await Eventually.Async(() => ranB.Ran.Count == waiting.Count, "a node of b ran b's waiting jobs", () => clockB.Advance(Poll));
                ranB.Ran.Select(r => r.Id).Should().BeEquivalentTo(waiting);
                ranB.Ran.Should().OnlyContain(r => r.App == "b");
                ranA.Ran.Should().BeEmpty();
            }
            finally
            {
                await StopAsync(nodeOfB);
            }
        }
        finally
        {
            await StopAsync(a);
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "REQ-205")]
    public async Task ARecurringJobOnlyADeclares_IsNeitherTriggeredNorOrphanedByTheSchedulerOfB_WhileBTriggersAndOrphansItsOwn()
    {
        await using var db = await server.CreateDatabaseAsync();
        var now = await db.NowAsync();
        await RunAndStopAsync(Build(db, "a", new FakeTimeProvider(now), new NamespaceRecorder(), configure: bellhop => bellhop
            .AddRecurring("a-nightly", "0 3 * * *", new NamespacedJob("a", 0))));
        await RunAndStopAsync(Build(db, "b", new FakeTimeProvider(now), new NamespaceRecorder(), configure: bellhop => bellhop
            .AddRecurring("b-retired", "0 4 * * *", new NamespacedJob("b", 0))));

        // Both nodes are long gone by the store's clock, so neither's declarations count any more.
        await db.ExecuteAsync("UPDATE bellhop.nodes SET last_heartbeat_at = last_heartbeat_at - interval '1 hour'");
        var timeB = new FakeTimeProvider(now);
        var clockB = new TriggerWaitClock(timeB);
        var logs = new CapturingLoggerProvider();
        var ranB = new NamespaceRecorder();
        var b = Build(db, "b", clockB, ranB, logs: logs, configure: bellhop => bellhop
            .AddRecurring("b-due", "0 5 * * *", new NamespacedJob("b", 7)));
        try
        {
            await b.StartAsync(Ct);
            await Eventually.Async(() => clockB.Waits >= 1, "B's scheduler ran its first pass");

            // Both namespaces' jobs fall due by the store's clock, within the misfire threshold.
            await db.ExecuteAsync("UPDATE bellhop.recurring_jobs SET next_run_at = now() - interval '5 seconds' WHERE name IN ('a-nightly', 'b-due')");
            var dueOfA = await db.ScalarAsync<DateTimeOffset>("SELECT next_run_at FROM bellhop.recurring_jobs WHERE name = 'a-nightly'");
            for (var pass = 0; pass < 3; pass++)
            {
                var waits = clockB.Waits;
                timeB.Advance(Poll);
                await Eventually.Async(() => clockB.Waits > waits, "B's scheduler ran another pass");
            }

            await Eventually.Async(() => ranB.Ran.Any(r => r.Number == 7), "B ran its own due recurring job", () => timeB.Advance(Poll));
            await using var a = db.CreateStore(namespaceName: "a");
            await using var ofB = db.CreateStore(namespaceName: "b");
            var inA = await a.GetRecurringJobsAsync(Ct);
            var inB = await ofB.GetRecurringJobsAsync(Ct);
            inA.Select(j => (j.Name, j.State, j.NextRunAt)).Should().Equal(
                [("a-nightly", RecurringJobState.Active, (DateTimeOffset?)dueOfA)], "B's scheduler neither triggers nor orphans a's recurring job");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs WHERE namespace = 'a'")).Should().Be(0, "no occurrence of a's job was created");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.recurring_occurrences WHERE name = 'a-nightly'")).Should().Be(0);
            inB.Select(j => (j.Name, j.State)).Should().BeEquivalentTo(
                [("b-due", RecurringJobState.Active), ("b-retired", RecurringJobState.Orphaned)],
                "B's scheduler orphans b's job that no running node of b declares");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs WHERE namespace = 'b' AND occurrence_id IS NOT NULL"))
                .Should().Be(1, "B triggered its own due job, in b");
            (await Manager(b).ListAsync(Ct)).Select(j => j.Name).Should().BeEquivalentTo(["b-due", "b-retired"]);
            logs.Entries.Where(e => e.EventId.Name == "RecurringJobOrphaned").Select(e => e.Message)
                .Should().ContainSingle().Which.Should().Contain("b-retired");
        }
        finally
        {
            await StopAsync(b);
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task ANodeDeclaringARecurringJobWhoseNameAnotherNamespaceHolds_FailsToStart_SayingNamesAreUniqueAcrossTheStore()
    {
        await using var db = await server.CreateDatabaseAsync();
        var now = await db.NowAsync();
        await RunAndStopAsync(Build(db, "a", new FakeTimeProvider(now), new NamespaceRecorder(), configure: bellhop => bellhop
            .AddRecurring("monthly-report", "0 3 1 * *", new NamespacedJob("a", 0))));
        await using var a = db.CreateStore(namespaceName: "a");
        var before = await a.GetRecurringJobsAsync(Ct);

        var b = Build(db, "b", new FakeTimeProvider(now), new NamespaceRecorder(), configure: bellhop => bellhop
            .AddRecurring("monthly-report", "0 4 1 * *", new NamespacedJob("b", 0)));
        try
        {
            var failure = await FluentActions.Awaiting(() => b.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

            failure.Which.Message.Should().Contain("\"monthly-report\"").And.Contain("unique across the store")
                .And.NotContain("\"a\"", "the message does not name another application's namespace");
            b.Node().State.Should().Be(NodeState.StartupFailed);
            (await a.GetRecurringJobsAsync(Ct)).Should().BeEquivalentTo(before, "a's recurring job is left as it was");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.recurring_jobs")).Should().Be(1);
            (await db.ScalarAsync<string>("SELECT namespace FROM bellhop.recurring_jobs WHERE name = 'monthly-report'")).Should().Be("a");
        }
        finally
        {
            await StopAsync(b);
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-21")]
    public async Task TheRecurringJobManagerOfB_AddingANameAHolds_Throws_AndActingOnIt_AnswersAsForAnUnknownName()
    {
        await using var db = await server.CreateDatabaseAsync();
        var now = await db.NowAsync();
        await RunAndStopAsync(Build(db, "a", new FakeTimeProvider(now), new NamespaceRecorder(), configure: bellhop => bellhop
            .AddRecurring("monthly-report", "0 3 1 * *", new NamespacedJob("a", 0))));
        await using var a = db.CreateStore(namespaceName: "a");
        var before = await a.GetRecurringJobsAsync(Ct);
        var b = Build(db, "b", new FakeTimeProvider(now), new NamespaceRecorder(), worker: false);
        try
        {
            await b.StartAsync(Ct);
            var manager = Manager(b);

            var added = await FluentActions.Awaiting(() => manager.AddAsync("monthly-report", "0 4 1 * *", new NamespacedJob("b", 0), ct: Ct))
                .Should().ThrowAsync<InvalidOperationException>();

            added.Which.Message.Should().Contain("\"monthly-report\"").And.Contain("unique across the store").And.NotContain("\"a\"");
            foreach (var (action, call) in new (string, Func<string, Task<object?>>)[]
            {
                ("pause", async name => await manager.PauseAsync(name, Ct)),
                ("resume", async name => await manager.ResumeAsync(name, Ct)),
                ("remove", async name => await manager.RemoveAsync(name, Ct)),
                ("trigger", async name => await manager.TriggerAsync(name, ct: Ct)),
                ("next occurrences", async name => await manager.GetNextOccurrencesAsync(name, 3, Ct)),
                ("last outcome", async name => await manager.GetLastOutcomeAsync(name, Ct)),
            })
            {
                (await OutcomeAsync(call, "monthly-report")).Should().Be(
                    await OutcomeAsync(call, "never-stored"), "{0} of a's recurring job from b answers as for a name never stored", action);
            }

            (await manager.ListAsync(Ct)).Should().BeEmpty("b holds no recurring job");
            (await a.GetRecurringJobsAsync(Ct)).Should().BeEquivalentTo(before, "b's calls changed nothing of a's");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
        }
        finally
        {
            await StopAsync(b);
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-19")]
    public async Task AClientOfA_CallingByTheIdOfAJobOnlyBHas_AnswersAsForAnIdNeverCreated_AndLeavesBsJobAsItWas()
    {
        await using var db = await server.CreateDatabaseAsync();
        var now = await db.NowAsync();
        var a = Build(db, "a", new FakeTimeProvider(now), new NamespaceRecorder(), worker: false);
        var b = Build(db, "b", new FakeTimeProvider(now), new NamespaceRecorder(), worker: false);
        try
        {
            await a.StartAsync(Ct);
            await b.StartAsync(Ct);
            var ofA = (await Client(a).EnqueueAsync(new NamespacedJob("a", 1), ct: Ct)).JobId;
            var ofB = new List<JobId>();
            for (var i = 1; i <= 3; i++)
            {
                ofB.Add((await Client(b).EnqueueAsync(new NamespacedJob("b", i), ct: Ct)).JobId);
            }

            var never = new JobId("0000000000000009999");
            var client = Client(a);
            foreach (var onlyInB in ofB)
            {
                var before = await Client(b).GetAsync(onlyInB, Ct);
                var history = await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.job_transitions WHERE job_id = {PostgresJobs.Number(onlyInB)}");

                (await client.GetAsync(onlyInB, Ct)).Should().BeNull().And.Be(await client.GetAsync(never, Ct));
                (await client.CancelAsync(onlyInB, Ct)).Should().Be(await client.CancelAsync(never, Ct)).And.BeNull();
                (await client.RequeueAsync(onlyInB, Ct)).Should().Be(await client.RequeueAsync(never, Ct)).And.BeFalse();
                (await client.DeleteAsync(onlyInB, Ct)).Should().Be(await client.DeleteAsync(never, Ct)).And.BeFalse();

                (await Client(b).GetAsync(onlyInB, Ct)).Should().BeEquivalentTo(before, "a's calls changed nothing of b's job {0}", onlyInB);
                (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.job_transitions WHERE job_id = {PostgresJobs.Number(onlyInB)}"))
                    .Should().Be(history, "a's calls recorded nothing on b's job {0}", onlyInB);
            }

            (await client.GetAsync(ofA, Ct))!.Payload.Should().Contain("\"a\"", "a's client reads a's own job");
            (await Client(b).GetAsync(ofA, Ct)).Should().BeNull("and b's does not");
        }
        finally
        {
            await StopAsync(a);
            await StopAsync(b);
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-20")]
    public async Task AJobEnqueuedInTheApplicationsTransaction_ByANodeOfA_IsStoredInAWhenItCommits_AndNowhereWhenItRollsBack()
    {
        await using var db = await server.CreateDatabaseAsync();
        var now = await db.NowAsync();
        var clock = new FakeTimeProvider(now);
        var ran = new NamespaceRecorder();
        var a = Build(db, "a", clock, ran);
        try
        {
            await a.StartAsync(Ct);
            await using var app = await db.OpenAsync();
            await using (var rollingBack = await app.BeginTransactionAsync(Ct))
            {
                await Client(a).EnqueueAsync(new NamespacedJob("a", 1), new EnqueueOptions { Transaction = rollingBack }, Ct);
                (await CountInTransactionAsync(app, rollingBack, "SELECT count(*) FROM bellhop.jobs WHERE namespace = 'a'"))
                    .Should().Be(1, "the job is written in a, in the application's transaction");
                await rollingBack.RollbackAsync(Ct);
            }

            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0, "a rolled-back job is never stored");

            JobId committed;
            await using (var committing = await app.BeginTransactionAsync(Ct))
            {
                committed = (await Client(a).EnqueueAsync(new NamespacedJob("a", 2), new EnqueueOptions { Transaction = committing }, Ct)).JobId;
                await committing.CommitAsync(Ct);
            }

            await Eventually.Async(() => !ran.Ran.IsEmpty, "a's worker ran the committed job", () => clock.Advance(Poll));
            ran.Ran.Should().Equal([("a", 2, committed)], "only the committed job runs");
            (await db.ScalarAsync<string>($"SELECT namespace FROM bellhop.jobs WHERE id = {PostgresJobs.Number(committed)}")).Should().Be("a");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(1);
            await using var inDefault = db.CreateStore();
            (await inDefault.GetJobAsync(committed, Ct)).Should().BeNull("the job is a's, not the default namespace's");
        }
        finally
        {
            await StopAsync(a);
        }
    }

    /// <summary>What a call by a recurring job's name answered, or threw, with the name written as NAME.</summary>
    private static async Task<string> OutcomeAsync(Func<string, Task<object?>> call, string name)
    {
        string outcome;
        try
        {
            var answer = await call(name);
            outcome = answer is System.Collections.IEnumerable list and not string
                ? $"answered [{string.Join(", ", list.Cast<object>())}]"
                : $"answered {answer ?? "null"}";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            outcome = $"threw {exception.GetType().FullName}: {exception.Message}";
        }

        return outcome.Replace(name, "NAME", StringComparison.Ordinal);
    }

    private static async Task<long> CountInTransactionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
