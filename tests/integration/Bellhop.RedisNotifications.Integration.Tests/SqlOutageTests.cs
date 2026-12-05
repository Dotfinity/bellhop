using Bellhop.Jobs;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.RedisNotifications.Tests;

/// <summary>
/// Two nodes on one SQL database with UseRedisNotifications through a Redis outage, on a Redis container of the class's
/// own that the tests stop and start: while Redis is down every job A enqueues is stored, and B picks each up at its
/// next poll, 1 s by default, with neither node stopping; once Redis is back, a later enqueue wakes B again with neither
/// node restarted. A node without UseRedisNotifications sends Redis nothing.
/// </summary>
public abstract class SqlOutageTests(DedicatedRedisServer redis)
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected DedicatedRedisServer Redis => redis;

    [Fact]
    [Trait("Req", "REQ-517")]
    [Trait("Req", "REQ-103")]
    public async Task WhileRedisIsDown_EveryJobEnqueuedOnA_IsStored_AndBPicksItUpAtItsNextPoll_OfOneSecondByDefault()
    {
        SkipUnlessContainer();
        await using var db = await CreateDatabaseAsync();
        var prefix = NotifiedNodes.Prefix();
        await using var b = await NotifiedNodes.StartWorkerAsync(db.StoreOf("b"), NotifiedNodes.Connection(redis, prefix + "b"), prefix);
        await using var a = await NotifiedNodes.StartClientAsync(db.StoreOf("a"), NotifiedNodes.Connection(redis, prefix + "a"), prefix);
        await NotifiedNodes.UntilWaitingAsync(b);
        b.PollInterval.Should().Be(TimeSpan.FromSeconds(1), "PollInterval is not configured");

        await redis.StopAsync();
        try
        {
            for (var round = 1; round <= 4; round++)
            {
                var waits = b.Store.WorkWaits;
                var id = await NotifiedNodes.EnqueueAsync(a, round).WaitAsync(TimeSpan.FromSeconds(10), Ct);
                (await db.Truth.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued, "round {0}'s job is stored, Redis or not", round);

                b.Clock.Advance(b.PollInterval);

                await NotifiedNodes.UntilSucceededAsync(db.Truth, id);
                (await NotifiedNodes.ClaimedByAsync(db.Truth, id)).Should().Be(b.Id);
                await NotifiedNodes.UntilWaitingAsync(b, waits);
            }

            await Eventually.Async(() => a.Logged("WakeupNotPublished").Count > 0, "A logged that it could not publish");
            a.Logged("WakeupNotPublished").Should().ContainSingle("A logs the outage once, not once per enqueue");
            b.Host.WorkerIsRunning().Should().BeTrue("no node stops while Redis is down");
            b.Logged("NodeStartFailed").Should().BeEmpty();
        }
        finally
        {
            await redis.StartAgainAsync();
        }
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    [Trait("Req", "REQ-517")]
    public async Task AfterRedisCameBack_ALaterEnqueueOnA_WakesBAgain_WithNeitherNodeRestarted()
    {
        SkipUnlessContainer();
        await using var db = await CreateDatabaseAsync();
        var prefix = NotifiedNodes.Prefix();
        await using var b = await NotifiedNodes.StartWorkerAsync(db.StoreOf("b"), NotifiedNodes.Connection(redis, prefix + "b"), prefix, NotifiedNodes.DayLongPoll);
        await using var a = await NotifiedNodes.StartClientAsync(db.StoreOf("a"), NotifiedNodes.Connection(redis, prefix + "a"), prefix);
        await NotifiedNodes.UntilWaitingAsync(b);
        await redis.StopAsync();
        JobId during;
        try
        {
            during = await NotifiedNodes.EnqueueAsync(a, 1);
            await Eventually.Async(() => a.Logged("WakeupNotPublished").Count == 1, "A's PUBLISH failed");
            (await db.Truth.GetJobAsync(during, Ct))!.State.Should().Be(JobState.Enqueued, "nothing woke B, whose poll is a day away");
        }
        finally
        {
            await redis.StartAgainAsync();
        }

        // B's subscription comes back with its connection: it then claims once, finding the job enqueued meanwhile.
        await NotifiedNodes.UntilSucceededAsync(db.Truth, during);
        await Eventually.Async(() => b.Logged("WakeupsRestored").Count > 0, "B's subscription came back");
        await Polling.UntilAsync(
            async () => (long)((RedisResult[])(await redis.AdminServer.ExecuteAsync("PUBSUB", "NUMSUB", NotificationCommands.WakeChannel(prefix)))!)[1] == 1,
            "B subscribes to the wake channel again");

        var after = await NotifiedNodes.EnqueueAsync(a, 2);

        await NotifiedNodes.UntilSucceededAsync(db.Truth, after);
        (await NotifiedNodes.ClaimedByAsync(db.Truth, after)).Should().Be(b.Id);
        b.Clock.GetUtcNow().Should().Be(JobNode.Start, "B's poll, a day away, never came: a wake-up woke it");
        await Eventually.Async(() => a.Logged("WakeupsPublishedAgain").Count == 1, "A logged that its publishes are back");
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task ANodeWithoutRedisNotifications_SendsRedisNothing()
    {
        SkipUnlessContainer();
        await using var db = await CreateDatabaseAsync();
        var start = redis.OpenScope();
        try
        {
            await using (var b = await JobNode.StartAsync(db.StoreOf("b"), worker: true))
            await using (var a = await JobNode.StartAsync(db.StoreOf("a")))
            {
                var id = await NotifiedNodes.EnqueueAsync(a);
                await JobNode.RunPromotionAsync([b]);
                await NotifiedNodes.UntilSucceededAsync(db.Truth, id);
            }

            // The admin connection may have named itself before the window, after the last outage: the server lists it.
            var end = await redis.SyncAsync();
            var listed = (await redis.AdminServer.ClientListAsync())
                .Where(c => c.Name is { Length: > 0 } && c.Address is System.Net.IPEndPoint)
                .ToDictionary(c => $"{((System.Net.IPEndPoint)c.Address!).Address}:{((System.Net.IPEndPoint)c.Address!).Port}", c => c.Name!, StringComparer.Ordinal);
            var lines = RecordingChecks.Attribute(redis.Recorder.Range(start, end), listed);
            lines.Where(l => l.Name != RedisServer.AdminName).Should().BeEmpty("no client but the test's own spoke to Redis");
        }
        finally
        {
            redis.CloseScope(start);
        }
    }

    private protected abstract Task<SqlDatabase> CreateDatabaseAsync();

    protected void SkipUnlessContainer()
    {
        if (!redis.IsContainer)
        {
            Assert.Skip($"The suite was given a Redis server ({RedisServer.ConnectionVariable}), which it never stops.");
        }
    }
}
