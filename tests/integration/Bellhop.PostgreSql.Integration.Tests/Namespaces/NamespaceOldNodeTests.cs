using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.PostgreSql.Schema;
using Bellhop.Storage;
using Microsoft.Extensions.Time.Testing;
using static Bellhop.PostgreSql.Tests.Namespaces.NamespaceApp;

namespace Bellhop.PostgreSql.Tests.Namespaces;

/// <summary>
/// Nodes of the release before namespaces on the same PostgreSQL schema as nodes that know them. Such a node records no
/// namespace with its heartbeat, and claims and reads every namespace's jobs, so a node of a namespace other than the
/// default refuses to start while one is alive. It counts as a node of the default namespace, which starts beside it.
/// </summary>
public sealed class NamespaceOldNodeTests(PostgresServer server)
{
    private static readonly TimeSpan _fiveMinutes = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-127")]
    public async Task ANodeOfA_StartingOnTheSchemaTheReleaseBeforeLeft_WhileANodeOfThatReleaseIsAlive_MigratesThenRefusesToStart_NamingIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await ReleaseBefore.MigrateToAsync(db, EmbeddedMigrations.ExpectedVersion - 1);
        await ReleaseBefore.HeartbeatAsync(db, "old-node-1", "namespaced-job");
        var now = await db.NowAsync();
        var logs = new CapturingLoggerProvider();
        var a = Build(db, "a", new FakeTimeProvider(now), new NamespaceRecorder(), logs: logs, configure: bellhop => bellhop
            .AddRecurring("a-nightly", "0 3 * * *", new NamespacedJob("a", 0)));
        try
        {
            var failure = await FluentActions.Awaiting(() => a.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

            failure.Which.Message.Should().Contain("Bellhop:Namespace is \"a\"").And.Contain("old-node-1")
                .And.Contain("only once every node of every application sharing the store runs this release");
            a.Node().State.Should().Be(NodeState.StartupFailed);
            (await db.ScalarAsync<int>("SELECT schema_version FROM bellhop.store_state")).Should().Be(EmbeddedMigrations.ExpectedVersion, "the migration ran before the check, which reads the nodes' namespaces");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.nodes")).Should().Be(1, "the refused node wrote no heartbeat");
            (await db.ScalarAsync<bool>("SELECT namespace IS NULL FROM bellhop.nodes WHERE node = 'old-node-1'")).Should().BeTrue();
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.recurring_jobs")).Should().Be(0, "the refused node reconciled nothing");
            logs.Entries.Should().NotContain(e => e.EventId.Name == "NodeRunning");
        }
        finally
        {
            await StopAsync(a);
        }
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(6, true)]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-127")]
    public async Task ANodeOfA_BesideANodeOfTheReleaseBefore_StartsOnlyOnceThatNodesHeartbeatIsOlderThanNodeLostAfter(int minutesOld, bool starts)
    {
        await using var db = await server.CreateDatabaseAsync();
        await (await db.CreateMigratedStoreAsync()).DisposeAsync();
        await ReleaseBefore.HeartbeatAsync(db, "old-node-1", "namespaced-job");
        await ReleaseBefore.HeartbeatAsync(db, "old-node-2", "namespaced-job");
        await db.ExecuteAsync($"UPDATE bellhop.nodes SET last_heartbeat_at = last_heartbeat_at - interval '{minutesOld} minutes'");
        var a = Build(db, "a", new FakeTimeProvider(await db.NowAsync()), new NamespaceRecorder());
        try
        {
            if (starts)
            {
                await a.StartAsync(Ct);

                a.Node().State.Should().Be(NodeState.Running, "both nodes of the release before are lost by NodeLostAfter, 5 minutes");
                await Polling.UntilAsync(
                    async () => await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.nodes WHERE namespace = 'a'") == 1,
                    "the node of a records its heartbeat with its namespace");
            }
            else
            {
                var failure = await FluentActions.Awaiting(() => a.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

                failure.Which.Message.Should().Contain("old-node-1, old-node-2", "both live nodes of the release before are named");
                a.Node().State.Should().Be(NodeState.StartupFailed);
            }
        }
        finally
        {
            await StopAsync(a);
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-127")]
    public async Task ANodeOfTheDefaultNamespace_StartsBesideALiveNodeOfTheReleaseBefore_AndRunsAJobThatNodeEnqueued()
    {
        await using var db = await server.CreateDatabaseAsync();
        await (await db.CreateMigratedStoreAsync()).DisposeAsync();
        await ReleaseBefore.HeartbeatAsync(db, "old-node-1", "namespaced-job");
        var enqueued = await ReleaseBefore.InsertJobAsync(db, "namespaced-job", "default");
        var clock = new FakeTimeProvider(await db.NowAsync());
        var ran = new NamespaceRecorder();
        var node = Build(db, null, clock, ran);
        try
        {
            await node.StartAsync(Ct);

            node.Node().State.Should().Be(NodeState.Running, "only a node of a namespace other than the default refuses");
            await Eventually.Async(() => !ran.Ran.IsEmpty, "the default node ran the job of the release before", () => clock.Advance(Poll));
            PostgresJobs.Number(ran.Ran.Single().Id).Should().Be(enqueued.ToString(System.Globalization.CultureInfo.InvariantCulture));

            // The node's first heartbeat runs beside its claims, so the job can finish before the node's record exists.
            const string Recorded = "SELECT count(*) FROM bellhop.nodes WHERE node <> 'old-node-1'";
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (await db.ScalarAsync<long>(Recorded) == 0)
            {
                DateTime.UtcNow.Should().BeBefore(deadline, "the node records its first heartbeat");
                await Task.Delay(2, Ct);
            }

            (await db.ScalarAsync<string>("SELECT namespace FROM bellhop.nodes WHERE node <> 'old-node-1'")).Should().Be(StoreNamespace.Default);
        }
        finally
        {
            await StopAsync(node);
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "REQ-124")]
    public async Task UnroutableMarking_CountsANodeOfTheReleaseBefore_AsANodeOfTheDefaultNamespaceOnly()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = await db.CreateMigratedStoreAsync();
        var a = root.ForNamespace("a");
        var b = root.ForNamespace("b");
        await ReleaseBefore.HeartbeatAsync(db, "old-node-1", "report");
        await b.RecordHeartbeatAsync(new NodeHeartbeat("b-node", ["report"]), Ct);
        var ofDefault = (await root.CreateJobAsync(new NewJob("report", "{}", "default"), "client", Ct)).JobId;
        var ofA = (await a.CreateJobAsync(new NewJob("report", "{}", "default"), "client", Ct)).JobId;
        await db.ExecuteAsync("UPDATE bellhop.jobs SET enqueued_at = enqueued_at - interval '1 hour'");

        (await root.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "default-sweeper", Ct))
            .Should().BeEmpty("the live node of the release before lists the name, and counts for the default namespace");
        (await a.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "a-sweeper", Ct)).Select(j => j.Id)
            .Should().Equal([ofA], "neither the node of the release before nor b's node routes a's jobs");
        (await root.GetJobAsync(ofDefault, Ct))!.State.Should().Be(JobState.Enqueued);

        (await a.GetNodesAsync(Ct)).Select(n => (n.Node, n.Namespace)).Should().Equal(
            [("old-node-1", (string?)null)], "a node reads its namespace's nodes and every node that records none, not b's");
        (await root.GetNodesAsync(Ct)).Select(n => (n.Node, n.Namespace)).Should().Equal([("old-node-1", (string?)null)]);
        (await b.GetNodesAsync(Ct)).Select(n => (n.Node, n.Namespace)).Should().Equal([("b-node", "b"), ("old-node-1", (string?)null)]);
    }
}
