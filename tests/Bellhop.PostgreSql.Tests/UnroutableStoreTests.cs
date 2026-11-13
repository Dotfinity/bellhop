using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests;

/// <summary>Node records, unroutable marking and the return of unroutable jobs on the PostgreSQL store.</summary>
public sealed class UnroutableStoreTests(PostgresServer server)
{
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "TECH-37")]
    public async Task Sweep_MarksTheJobsNoLiveNodeLists_EnqueuedLongestFirst_UpToItsCount_RecordingEach()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var oldest = await store.CreateJobAsync(new NewJob("old-report", "{\"Month\":11}", "reports", priority: 3), "client", Ct);
        var listed = await store.CreateJobAsync(new NewJob("report.monthly", "{}", "default"), "client", Ct);
        var newer = await store.CreateJobAsync(new NewJob("old-report", "{}", "default"), "client", Ct);
        var fresh = await store.CreateJobAsync(new NewJob("old-report", "{}", "default"), "client", Ct);
        await db.ExecuteAsync($"UPDATE bellhop.jobs SET enqueued_at = enqueued_at - interval '1 hour' WHERE id < {long.Parse(fresh.Value, CultureInfo.InvariantCulture)}");
        await db.ExecuteAsync($"UPDATE bellhop.jobs SET enqueued_at = enqueued_at - interval '1 minute' WHERE id = {long.Parse(oldest.Value, CultureInfo.InvariantCulture)}");
        await store.RecordHeartbeatAsync(new NodeHeartbeat("b", ["report.monthly"]), Ct);
        await store.RecordHeartbeatAsync(new NodeHeartbeat("lost", ["old-report"]), Ct);
        await db.ExecuteAsync("UPDATE bellhop.nodes SET last_heartbeat_at = last_heartbeat_at - interval '1 hour' WHERE node = 'lost'");
        var before = (await store.GetJobAsync(oldest, Ct))!;

        var first = await store.MarkUnroutableJobsAsync(FiveMinutes, FiveMinutes, 1, "sweeper", Ct);
        var second = await store.MarkUnroutableJobsAsync(FiveMinutes, FiveMinutes, 10, "sweeper", Ct);

        var after = first.Should().ContainSingle().Which;
        after.Should().BeEquivalentTo(before, o => o.Excluding(j => j.State), "only the state changes");
        after.State.Should().Be(JobState.Unroutable);
        second.Select(j => j.Id).Should().Equal([newer], "a live node lists one name, a lost node's names do not count, and a fresh job waits");
        (await store.MarkUnroutableJobsAsync(FiveMinutes, FiveMinutes, 10, "sweeper", Ct)).Should().BeEmpty("each job is marked once");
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
        var job = await store.CreateJobAsync(new NewJob("old-report", "{}", "default"), "client", Ct);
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
            await write.ExecuteNonQueryAsync(Ct);
        }

        var sweep = store.MarkUnroutableJobsAsync(FiveMinutes, FiveMinutes, 10, "a", Ct);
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
