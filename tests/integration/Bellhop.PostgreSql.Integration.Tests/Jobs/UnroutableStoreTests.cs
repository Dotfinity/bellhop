using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>Node records, unroutable marking and the return of unroutable jobs on the PostgreSQL store.</summary>
public sealed class UnroutableStoreTests(PostgresServer server)
{
    private static readonly TimeSpan _fiveMinutes = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-60")]
    [Trait("Req", "TECH-37")]
    public async Task Heartbeat_RecordsTheNodesNamesAndRecurringJobs_ReplacingItsEarlierRecord()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var migrated = await db.CreateMigratedStoreAsync();
        var now = await FrozenNow.InstallAsync(db);
        await using var store = now.CreateStore();
        (await store.GetNodesAsync(Ct)).Should().BeEmpty();

        await store.RecordHeartbeatAsync(new NodeHeartbeat("b", ["report.monthly", "old-report"], new Dictionary<string, string> { ["nightly"] = "h1" }), Ct);
        await store.RecordHeartbeatAsync(new NodeHeartbeat("a", []), Ct);
        var first = (await store.GetNodesAsync(Ct)).Single(n => n.Node == "b");
        await now.SetAsync(now.At.AddSeconds(1));
        await store.RecordHeartbeatAsync(new NodeHeartbeat("b", ["report.monthly"]), Ct);

        var nodes = await store.GetNodesAsync(Ct);
        nodes.Select(n => n.Node).Should().Equal("a", "b");
        nodes[0].Names.Should().BeEmpty();
        nodes[0].RecurringJobs.Should().BeEmpty();
        first.Names.Should().BeEquivalentTo(["report.monthly", "old-report"]);
        first.RecurringJobs.Should().Equal(new Dictionary<string, string> { ["nightly"] = "h1" });
        nodes[1].Names.Should().BeEquivalentTo(["report.monthly"], "a heartbeat replaces what the node's earlier one recorded");
        nodes[1].RecurringJobs.Should().BeEmpty();
        (first.LastHeartbeatAt, nodes[1].LastHeartbeatAt).Should().Be((now.At.AddSeconds(-1), now.At), "each heartbeat records the database's now()");
    }

    [Fact]
    [Trait("Req", "REQ-125")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "TECH-37")]
    public async Task Return_EnqueuesTheUnroutableJobsTheNodeHasAHandlerFor_OldestFirst_UpToItsCount_AndEachOnce()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var ids = new List<JobId>();
        foreach (var name in new[] { "old-report", "report.monthly", "other", "old-report" })
        {
            ids.Add((await store.CreateJobAsync(new NewJob(name, "{}", "default"), "client", Ct)).JobId);
        }

        await db.ExecuteAsync("UPDATE bellhop.jobs SET enqueued_at = enqueued_at - interval '1 hour'");
        await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "a", Ct);
        var b = new NodeHeartbeat("b", ["report.monthly", "old-report"]);

        (await store.ReturnUnroutableJobsAsync(new NodeHeartbeat("c", []), 10, Ct)).Should().BeEmpty("c has no handlers");
        (await store.ReturnUnroutableJobsAsync(b, 2, Ct)).Should().Equal(ids[0], ids[1]);
        (await store.ReturnUnroutableJobsAsync(b, 2, Ct)).Should().Equal(ids[3]);
        (await store.ReturnUnroutableJobsAsync(b, 2, Ct)).Should().BeEmpty("each job is returned once");

        (await store.GetJobAsync(ids[2], Ct))!.State.Should().Be(JobState.Unroutable, "b has no handler for its name");
        var returned = (await store.GetJobHistoryAsync(ids[0], Ct))![^1];
        (returned.From, returned.To, returned.Reason, returned.Node).Should().Be(
            (JobState.Unroutable, JobState.Enqueued, JobTransitionReason.HandlerRegistered, "b"));
        (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "a", Ct)).Should().BeEmpty("a returned job waits afresh from its return");
        (await store.ClaimJobAsync(new JobClaim("b", ["default"], ["old-report"], _fiveMinutes), Ct))!.Job.Id.Should().Be(ids[0]);
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "TECH-37")]
    public async Task Sweep_MarksTheJobsNoLiveNodeLists_EnqueuedLongestFirst_UpToItsCount_RecordingEach()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var oldest = (await store.CreateJobAsync(new NewJob("old-report", "{\"Month\":11}", "reports", priority: 3), "client", Ct)).JobId;
        var listed = (await store.CreateJobAsync(new NewJob("report.monthly", "{}", "default"), "client", Ct)).JobId;
        var newer = (await store.CreateJobAsync(new NewJob("old-report", "{}", "default"), "client", Ct)).JobId;
        var fresh = (await store.CreateJobAsync(new NewJob("old-report", "{}", "default"), "client", Ct)).JobId;
        await db.ExecuteAsync($"UPDATE bellhop.jobs SET enqueued_at = enqueued_at - interval '1 hour' WHERE id < {long.Parse(fresh.Value, CultureInfo.InvariantCulture)}");
        await db.ExecuteAsync($"UPDATE bellhop.jobs SET enqueued_at = enqueued_at - interval '1 minute' WHERE id = {long.Parse(oldest.Value, CultureInfo.InvariantCulture)}");
        await store.RecordHeartbeatAsync(new NodeHeartbeat("b", ["report.monthly"]), Ct);
        await store.RecordHeartbeatAsync(new NodeHeartbeat("lost", ["old-report"]), Ct);
        await db.ExecuteAsync("UPDATE bellhop.nodes SET last_heartbeat_at = last_heartbeat_at - interval '1 hour' WHERE node = 'lost'");
        var before = (await store.GetJobAsync(oldest, Ct))!;

        var first = await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 1, "sweeper", Ct);
        var second = await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "sweeper", Ct);

        var after = first.Should().ContainSingle().Which;
        after.Should().BeEquivalentTo(before, o => o.Excluding(j => j.State), "only the state changes");
        after.State.Should().Be(JobState.Unroutable);
        second.Select(j => j.Id).Should().Equal([newer], "a live node lists one name, a lost node's names do not count, and a fresh job waits");
        (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "sweeper", Ct)).Should().BeEmpty("each job is marked once");
        (await store.GetJobAsync(listed, Ct))!.State.Should().Be(JobState.Enqueued);
        (await store.GetJobAsync(fresh, Ct))!.State.Should().Be(JobState.Enqueued);
        var marked = (await store.GetJobHistoryAsync(oldest, Ct))![^1];
        (marked.From, marked.To, marked.Reason, marked.Node, marked.Failure).Should().Be(
            (JobState.Enqueued, JobState.Unroutable, JobTransitionReason.Unroutable, "sweeper", (JobFailure?)null));
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "TECH-37")]
    public async Task Sweep_WaitsForAHeartbeatInProgress_SoAJobItsNodeListsIsNeverMarked()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var job = (await store.CreateJobAsync(new NewJob("old-report", "{}", "default"), "client", Ct)).JobId;
        await db.ExecuteAsync("UPDATE bellhop.jobs SET enqueued_at = enqueued_at - interval '1 hour'");

        // Node b's first heartbeat, written by the store's own statement and held uncommitted.
        await using var session = await db.OpenAsync();
        await using var heartbeat = await session.BeginTransactionAsync(Ct);
        await using (var write = new NpgsqlCommand(new StoreSql("bellhop").RecordHeartbeat, session, heartbeat))
        {
            write.Parameters.Add(new NpgsqlParameter("node", NpgsqlDbType.Text) { Value = "b" });
            write.Parameters.Add(new NpgsqlParameter("names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = new List<string> { "old-report" } });
            write.Parameters.Add(new NpgsqlParameter("recurring_keys", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = Array.Empty<string>() });
            write.Parameters.Add(new NpgsqlParameter("recurring_values", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = Array.Empty<string>() });
            write.Parameters.Add(new NpgsqlParameter("namespace", NpgsqlDbType.Text) { Value = "default" });
            await write.ExecuteNonQueryAsync(Ct);
        }

        var sweep = store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "a", Ct);
        await Polling.UntilAsync(
            async () => sweep.IsCompleted || await db.ScalarAsync<bool>(
                """
                SELECT EXISTS (SELECT 1 FROM pg_locks WHERE relation = 'bellhop.nodes'::regclass AND NOT granted
                    AND database = (SELECT oid FROM pg_database WHERE datname = current_database()))
                """),
            "the sweep has ended or waits for the heartbeat");
        await heartbeat.CommitAsync(Ct);

        (await sweep).Should().BeEmpty("node b lists the job's name by the time the sweep reads the node records");
        (await store.GetJobAsync(job, Ct))!.State.Should().Be(JobState.Enqueued);
        (await store.GetJobHistoryAsync(job, Ct))!.Select(t => t.Reason).Should().Equal(JobTransitionReason.Created);
    }
}
