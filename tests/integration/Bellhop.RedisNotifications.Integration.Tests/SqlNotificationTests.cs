using Bellhop.Jobs;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.RedisNotifications.Tests;

/// <summary>
/// Two nodes on one SQL database with UseRedisNotifications, in one test process, on the suite's Redis: an enqueue on A
/// wakes an idle B, which claims the job long before its next poll; and under signals the test injects, the nodes send
/// Redis nothing that reads or writes a key while every job stays what the database holds. Each test runs on a database
/// and a Redis prefix of its own.
/// </summary>
public abstract class SqlNotificationTests(RedisServer redis)
{
    private static readonly string[] _expected =
    [
        "->Enqueued:Created Enqueued>Processing:Claimed Processing>Succeeded:Succeeded",
        "->Enqueued:Created Enqueued>Processing:Claimed Processing>Failed:Failed Failed>Enqueued:Promoted Enqueued>Processing:Claimed Processing>Succeeded:Succeeded",
    ];

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task AnIdleNode_ClaimsAJobAnotherNodeEnqueuedThroughItsClient_LongBeforeItsNextPoll()
    {
        await using var db = await CreateDatabaseAsync();
        using var recording = new RedisRecording(redis);
        var prefix = NotifiedNodes.Prefix();
        var (nameA, nameB) = (prefix + "a", prefix + "b");
        await using var b = await NotifiedNodes.StartWorkerAsync(db.StoreOf("b"), NotifiedNodes.Connection(redis, nameB), prefix, NotifiedNodes.DayLongPoll);
        await using var a = await NotifiedNodes.StartClientAsync(db.StoreOf("a"), NotifiedNodes.Connection(redis, nameA), prefix);
        await NotifiedNodes.UntilWaitingAsync(b);

        var id = await NotifiedNodes.EnqueueAsync(a);

        await NotifiedNodes.UntilSucceededAsync(db.Truth, id);
        (await NotifiedNodes.ClaimedByAsync(db.Truth, id)).Should().Be(b.Id);
        b.Clock.GetUtcNow().Should().Be(JobNode.Start, "B's clock never reached its poll, a day away: a wake-up ended its wait");
        (await recording.LinesAsync()).Should().Contain(
            l => l.Name == nameA && l.Line.Command == "PUBLISH" && l.Line.Arguments[1] == NotificationCommands.WakeChannel(prefix),
            "A's enqueue published a wake-up on the namespace's channel");
    }

    [Fact]
    [Trait("Req", "INV-501")]
    [Trait("Req", "REQ-516")]
    public async Task TwoNodesUnderInjectedSignals_NeverReadOrWriteAKey_AndEveryJobIsWhatTheDatabaseHolds()
    {
        await using var db = await CreateDatabaseAsync();
        using var recording = new RedisRecording(redis);
        var prefix = NotifiedNodes.Prefix();
        var (nameA, nameB) = (prefix + "a", prefix + "b");
        var lossy = 0;
        await using var application = await ConnectionMultiplexer.ConnectAsync(NotifiedNodes.Connection(redis, nameB) + ",tiebreaker=");
        var multiplexerOfB = LossyMultiplexer.Wrap(application, () => Interlocked.Increment(ref lossy) % 3 == 0);
        var random = new Random(501);
        await using var publisher = await ConnectionMultiplexer.ConnectAsync(NotifiedNodes.Connection(redis, prefix + "attacker"));

        await using var run = await NotificationRun.StartAsync(
            db.Truth,
            db.StoreOf,
            a => a.UseRedisNotifications(NotifiedNodes.Connection(redis, nameA), o => o.KeyPrefix = prefix),
            b => b.UseRedisNotifications(multiplexerOfB, o => o.KeyPrefix = prefix));
        await InjectedSignals.PublishAsync(publisher, prefix, random, 10);
        var ids = await run.EnqueueAsync(plain: 6, flaky: 3);
        await run.DrainAsync(ids, () => InjectedSignals.PublishAsync(publisher, prefix, random, 5));

        (await run.HistoriesAsync(ids)).Should().OnlyContain(h => _expected.Contains(h), "each job moved as a node polling the database moves it");
        foreach (var id in ids)
        {
            var held = await ReadAsync(db.Truth, id);
            (await ReadAsync(run.StoreOfA, id)).Should().BeEquivalentTo(held, "A reads job {0} as the database holds it", id);
            (await ReadAsync(run.StoreOfB, id)).Should().BeEquivalentTo(held, "B reads job {0} as the database holds it", id);
        }

        var before = await SnapshotAsync(db.Truth, ids);
        var claims = run.A.Store.ClaimCalls;
        await publisher.GetSubscriber().PublishAsync(RedisChannel.Literal(NotificationCommands.WakeChannel(prefix)), "9223372036854775000");
        await Eventually.Async(() => run.A.Store.ClaimCalls > claims, "the signal woke A, which claimed from the database");
        (await SnapshotAsync(db.Truth, ids)).Should().BeEquivalentTo(before, "a signal for a job that does not exist changes nothing");
        await run.DisposeAsync();

        var lines = await recording.LinesAsync();
        NotificationCommands.Violations(lines, name => name == nameA || name == nameB, prefix).Should().BeEmpty();
        lines.Should().Contain(l => l.Name == nameA && l.Line.Command == "PUBLISH");
        lines.Where(l => l.Line.Command == "SUBSCRIBE").Select(l => l.Name).Should().Contain([nameA, nameB]);
    }

    private protected abstract Task<SqlDatabase> CreateDatabaseAsync();

    private static async Task<(JobInfo? Job, IReadOnlyList<JobTransition>? History)> ReadAsync(IJobStore store, JobId id) =>
        (await store.GetJobAsync(id, Ct), await store.GetJobHistoryAsync(id, Ct));

    private static async Task<object> SnapshotAsync(IJobStore store, IReadOnlyList<JobId> ids)
    {
        var jobs = new List<(JobInfo?, IReadOnlyList<JobTransition>?)>();
        foreach (var id in ids)
        {
            jobs.Add(await ReadAsync(store, id));
        }

        return new { Jobs = jobs, Depths = await store.GetQueueDepthsAsync(Ct) };
    }
}
