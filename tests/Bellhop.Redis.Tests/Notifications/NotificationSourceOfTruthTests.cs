using Bellhop.Jobs;
using Bellhop.Redis.Notifications;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Notifications;

/// <summary>
/// With UseRedisNotifications the store the nodes are given stays the only source of truth. Two worker nodes on one
/// store run enqueues, claims, retries and completions, and answer the dashboard's reads, while the test publishes
/// signals of its own (duplicated, naming jobs that do not exist, arbitrary bytes) and B's connection loses some on the
/// way, and while the same Redis holds a Redis-store installation's jobs under the nodes' prefix and namespace. The
/// nodes' connections send only PUBLISH, SUBSCRIBE and UNSUBSCRIBE, never naming a key; every job is the store's own;
/// the installation's jobs are never touched; and a signal naming a job that does not exist makes a node claim through
/// the store, as a poll would, and changes nothing.
/// </summary>
public sealed class NotificationSourceOfTruthTests(RedisServer server) : RedisTest(server)
{
    [Fact]
    [Trait("Req", "INV-501")]
    [Trait("Req", "REQ-516")]
    public async Task TwoNodesUnderInjectedSignals_NeverReadOrWriteAKey_AndEveryJobIsTheStoresOwn()
    {
        var installation = Scope.CreateStore();
        await installation.MigrateAsync(Ct);
        var foreign = (await installation.CreateJobsAsync(
            [new NewJob("PlainJob", """{"To":"x@example.com","Count":1}""", "default"), new NewJob("PlainJob", "{}", "default")], "elsewhere", Ct))
            .Select(c => c.JobId).ToList();
        var foreignBefore = await ReadAsync(installation, foreign);
        var connectionOfA = Scope.ConnectionString();
        var lossy = 0;
        var multiplexerOfB = LossyMultiplexer.Wrap(await Scope.ConnectAsync("tiebreaker="), () => Interlocked.Increment(ref lossy) % 3 == 0);
        var nodes = new HashSet<string>(StringComparer.Ordinal) { ClientName(connectionOfA), ((IConnectionMultiplexer)multiplexerOfB).ClientName };
        var random = new Random(501);

        await using var run = await NotificationRun.StartAsync(
            a => a.UseRedisNotifications(connectionOfA, o => o.KeyPrefix = Scope.Prefix),
            b => b.UseRedisNotifications(multiplexerOfB, o => o.KeyPrefix = Scope.Prefix));
        await InjectedSignals.PublishAsync(Server.Admin, Scope.Prefix, random, 10);
        var ids = await run.EnqueueAsync(plain: 8, flaky: 4);
        await run.DrainAsync(ids, () => InjectedSignals.PublishAsync(Server.Admin, Scope.Prefix, random, 5));

        foreach (var id in ids)
        {
            var stored = await ReadAsync(run.Store, [id]);
            (await ReadAsync(run.StoreOfA, [id])).Should().BeEquivalentTo(stored, "A reads job {0} as the store holds it", id);
            (await ReadAsync(run.StoreOfB, [id])).Should().BeEquivalentTo(stored, "B reads job {0} as the store holds it", id);
        }

        (await run.HistoriesAsync(ids)).Should().OnlyContain(
            h => h == "->Enqueued:Created Enqueued>Processing:Claimed Processing>Succeeded:Succeeded"
                || h == "->Enqueued:Created Enqueued>Processing:Claimed Processing>Failed:Failed Failed>Enqueued:Promoted Enqueued>Processing:Claimed Processing>Succeeded:Succeeded",
            "each job moved as a node polling the store moves it");
        await DashboardReadsAreTheStoresAsync(run);
        await AnUnknownJobsSignal_MakesANodeClaim_AndChangesNothingAsync(run, ids);
        await run.DisposeAsync();

        (await ReadAsync(installation, foreign)).Should().BeEquivalentTo(foreignBefore, "the nodes never touched the Redis store's jobs");
        (await run.Store.GetJobCountsAsync(TimeSpan.FromDays(1), Ct)).ByState.Values.Sum().Should().Be(ids.Count, "no job came from Redis");
        var lines = await Scope.AllRecordedAsync();
        NotificationCommands.Violations(lines, nodes.Contains, Scope.Prefix).Should().BeEmpty();
        lines.Should().Contain(l => l.Name == ClientName(connectionOfA) && l.Line.Command == "PUBLISH", "A's enqueues published");
        lines.Where(l => l.Line.Command == "SUBSCRIBE").Select(l => l.Name).Should().Contain(nodes, "both nodes subscribed");
    }

    private async Task AnUnknownJobsSignal_MakesANodeClaim_AndChangesNothingAsync(NotificationRun run, IReadOnlyList<JobId> ids)
    {
        var before = await SnapshotAsync(run.Store, ids);
        var claims = run.A.Store.ClaimCalls;

        await Server.Admin.GetSubscriber().PublishAsync(RedisChannel.Literal(NotificationCommands.WakeChannel(Scope.Prefix)), "9223372036854775000");
        await Polling.UntilAsync(() => Task.FromResult(run.A.Store.ClaimCalls > claims), "the signal woke A, which claimed from the store", TimeSpan.FromSeconds(15));

        (await SnapshotAsync(run.Store, ids)).Should().BeEquivalentTo(before, "a signal for a job that does not exist changes nothing");
        (await run.Store.GetJobAsync(new JobId("9223372036854775000"), Ct)).Should().BeNull();
    }

    private static async Task DashboardReadsAreTheStoresAsync(NotificationRun run)
    {
        foreach (var node in new[] { run.StoreOfA, run.StoreOfB })
        {
            node.Should().BeOfType<RedisNotifyingJobStore>();
            (await node.QueryJobsAsync(new JobQuery(), new JobIndexPage(100), Ct)).Should().BeEquivalentTo(await run.Store.QueryJobsAsync(new JobQuery(), new JobIndexPage(100), Ct));
            (await node.GetJobCountsAsync(TimeSpan.FromDays(1), Ct)).Should().BeEquivalentTo(await run.Store.GetJobCountsAsync(TimeSpan.FromDays(1), Ct));
            (await node.GetQueueDepthsAsync(Ct)).Should().BeEquivalentTo(await run.Store.GetQueueDepthsAsync(Ct));
            (await node.GetNodesAsync(Ct)).Should().BeEquivalentTo(await run.Store.GetNodesAsync(Ct));
            (await node.GetProcessingControlsAsync(Ct)).Should().BeEquivalentTo(await run.Store.GetProcessingControlsAsync(Ct));
        }
    }

    private static async Task<object> SnapshotAsync(IJobStore store, IReadOnlyList<JobId> ids) => new
    {
        Jobs = await ReadAsync(store, ids),
        Depths = await store.GetQueueDepthsAsync(Ct),
        Counts = (await store.GetJobCountsAsync(TimeSpan.FromDays(1), Ct)).ByState,
    };

    private static async Task<IReadOnlyList<(JobInfo? Job, IReadOnlyList<JobTransition>? History)>> ReadAsync(IJobStore store, IReadOnlyList<JobId> ids)
    {
        var read = new List<(JobInfo?, IReadOnlyList<JobTransition>?)>();
        foreach (var id in ids)
        {
            read.Add((await store.GetJobAsync(id, Ct), await store.GetJobHistoryAsync(id, Ct)));
        }

        return read;
    }

    private static string ClientName(string connectionString) =>
        connectionString.Split(',').Single(p => p.StartsWith("name=", StringComparison.Ordinal))["name=".Length..];
}
