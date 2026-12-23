using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store's queue depths, which the queue-depth gauge reads, and how long a claimed job had waited, which
/// the scheduling-lag histogram records.
/// </summary>
public sealed class QueueDepthStoreTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task EmptyStore_HasNoQueueWithADepth()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));

        (await store.GetQueueDepthsAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task QueueDepths_CountTheEnqueuedJobsOfEachQueue_PausedQueuesIncluded_ButNoJobThatIsNotEnqueued()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);
        foreach (var queue in new[] { "mail", "mail", "reports", "paused" })
        {
            await store.CreateJobAsync(new NewJob("a", "{}", queue), "client", Ct);
        }

        await store.CreateJobAsync(new NewJob("a", "{}", "later", delay: TimeSpan.FromHours(1)), "client", Ct);
        await store.SetQueuePausedAsync("paused", true, Ct);
        await store.ClaimJobAsync(new JobClaim("node", ["reports"], ["a"], _lease), Ct);

        (await store.GetQueueDepthsAsync(Ct)).Should().BeEquivalentTo(new Dictionary<string, long> { ["mail"] = 2, ["paused"] = 1 });
    }

    [Fact]
    [Trait("Req", "NFR-55")]
    public async Task Claim_SaysHowLongTheJobHadWaitedSinceItWasLastEnqueued_ByTheStoresClock()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var id = (await store.CreateJobAsync(new NewJob("a", "{}", "default", maxAttempts: 2), "client", Ct)).JobId;
        clock.Now += TimeSpan.FromSeconds(12);

        var first = (await store.ClaimJobAsync(new JobClaim("node", ["default"], ["a"], _lease), Ct))!;
        first.Waited.Should().Be(TimeSpan.FromSeconds(12));

        (await store.EndRunAsync(id, first.LeaseToken, "node", RunOutcome.HandedBack, Ct)).Should().NotBeNull();
        clock.Now += TimeSpan.FromSeconds(3);
        (await store.ClaimJobAsync(new JobClaim("node", ["default"], ["a"], _lease), Ct))!.Waited.Should().Be(
            TimeSpan.FromSeconds(3), "the wait counts from when the job was enqueued again");
    }
}
