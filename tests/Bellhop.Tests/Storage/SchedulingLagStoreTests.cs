using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store's scheduling lag: how long the enqueued job that has waited longest has waited to be claimed,
/// by the store's clock, leaving out the jobs an operator holds back on purpose.
/// </summary>
public sealed class SchedulingLagStoreTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-46")]
    public async Task EmptyStore_HasNoLag()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));

        (await store.GetSchedulingLagAsync(Ct)).Should().Be(TimeSpan.Zero);
    }

    [Fact]
    [Trait("Req", "REQ-46")]
    public async Task Lag_IsTheLongestWaitOfAnyEnqueuedJob_InAnyQueueOrPriority_ByTheStoresClock()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);
        await store.CreateJobAsync(new NewJob("a", "{}", "first", priority: 5), "client", Ct);
        clock.Now += TimeSpan.FromSeconds(10);
        await store.CreateJobAsync(new NewJob("a", "{}", "second", priority: -5), "client", Ct);
        clock.Now += TimeSpan.FromSeconds(10);
        await store.CreateJobAsync(new NewJob("a", "{}", "second", priority: 9), "client", Ct);
        clock.Now += TimeSpan.FromSeconds(30);

        var lag = await store.GetSchedulingLagAsync(Ct);

        lag.Should().Be(TimeSpan.FromSeconds(50));
    }

    [Fact]
    [Trait("Req", "REQ-46")]
    public async Task ClaimedJob_StopsCounting_AndTheNextLongestWaitIsTheLag()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);
        await store.CreateJobAsync(new NewJob("a", "{}", "default"), "client", Ct);
        clock.Now += TimeSpan.FromSeconds(20);
        await store.CreateJobAsync(new NewJob("b", "{}", "default"), "client", Ct);
        clock.Now += TimeSpan.FromSeconds(5);

        await store.ClaimJobAsync(new JobClaim("node", ["default"], ["a"], _lease), Ct);

        (await store.GetSchedulingLagAsync(Ct)).Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    [Trait("Req", "REQ-46")]
    public async Task ScheduledJob_CountsOnlyFromWhenItWasPromoted()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);
        await store.CreateJobAsync(new NewJob("a", "{}", "default", delay: TimeSpan.FromMinutes(10)), "client", Ct);
        clock.Now += TimeSpan.FromMinutes(20);
        var scheduledOnly = await store.GetSchedulingLagAsync(Ct);

        await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "promoter", Ct);
        clock.Now += TimeSpan.FromSeconds(3);

        scheduledOnly.Should().Be(TimeSpan.Zero, "a scheduled job is not waiting to be claimed, even past its due time");
        (await store.GetSchedulingLagAsync(Ct)).Should().Be(TimeSpan.FromSeconds(3));
    }

    [Fact]
    [Trait("Req", "REQ-46")]
    public async Task RetriedJob_CountsFromWhenItLastEnteredEnqueued()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);
        await store.CreateJobAsync(new NewJob("a", "{}", "default"), "client", Ct);
        clock.Now += TimeSpan.FromMinutes(30);
        var claimed = (await store.ClaimJobAsync(new JobClaim("node", ["default"], ["a"], _lease), Ct))!;
        await store.MarkJobFailedAsync(
            claimed.Job.Id, claimed.LeaseToken, "node", new JobFailure("System.InvalidOperationException", "it failed", "trace"),
            TimeSpan.FromSeconds(10), JobTransitionReason.Failed, null, Ct);
        clock.Now += TimeSpan.FromSeconds(10);
        await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "promoter", Ct);
        clock.Now += TimeSpan.FromSeconds(2);

        (await store.GetSchedulingLagAsync(Ct)).Should().Be(TimeSpan.FromSeconds(2), "the wait before its first claim is over");
    }

    [Fact]
    [Trait("Req", "REQ-46")]
    public async Task JobHeldBackByAQueuesConcurrencyLimit_Counts()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);
        await store.SetQueueConcurrencyLimitAsync("default", 1, Ct);
        await store.CreateJobAsync(new NewJob("a", "{}", "default"), "client", Ct);
        await store.CreateJobAsync(new NewJob("a", "{}", "default"), "client", Ct);
        await store.ClaimJobAsync(new JobClaim("node", ["default"], ["a"], _lease), Ct);
        clock.Now += TimeSpan.FromMinutes(2);

        (await store.ClaimJobAsync(new JobClaim("node", ["default"], ["a"], _lease), Ct)).Should().BeNull("the limit is reached");
        (await store.GetSchedulingLagAsync(Ct)).Should().Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    [Trait("Req", "REQ-46")]
    public async Task JobsInAPausedQueue_DoNotCount_ButOtherQueuesStillDo_AndCountAgainOnceResumed()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);
        await store.CreateJobAsync(new NewJob("a", "{}", "paused"), "client", Ct);
        clock.Now += TimeSpan.FromMinutes(1);
        await store.CreateJobAsync(new NewJob("a", "{}", "open"), "client", Ct);
        clock.Now += TimeSpan.FromSeconds(5);
        await store.SetQueuePausedAsync("paused", true, Ct);

        var whilePaused = await store.GetSchedulingLagAsync(Ct);
        await store.SetQueuePausedAsync("paused", false, Ct);
        var resumed = await store.GetSchedulingLagAsync(Ct);

        whilePaused.Should().Be(TimeSpan.FromSeconds(5));
        resumed.Should().Be(TimeSpan.FromSeconds(65));
    }

    [Fact]
    [Trait("Req", "REQ-46")]
    public async Task MaintenancePause_LeavesNoLag_UntilItEnds()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);
        await store.CreateJobAsync(new NewJob("a", "{}", "default"), "client", Ct);
        clock.Now += TimeSpan.FromHours(1);
        await store.SetMaintenanceAsync(true, Ct);

        var during = await store.GetSchedulingLagAsync(Ct);
        await store.SetMaintenanceAsync(false, Ct);
        var after = await store.GetSchedulingLagAsync(Ct);

        during.Should().Be(TimeSpan.Zero);
        after.Should().Be(TimeSpan.FromHours(1));
    }

    [Fact]
    [Trait("Req", "REQ-46")]
    public async Task CancelledCall_Throws()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.GetSchedulingLagAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }
}
