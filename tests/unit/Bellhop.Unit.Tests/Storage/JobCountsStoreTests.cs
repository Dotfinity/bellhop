using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store's job counts, which the dashboard's overview reads: every state's count, and the successes and
/// failed attempts of the window before the store's time, with jobs moved through the store's own operations.
/// </summary>
public sealed class JobCountsStoreTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _window = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _tick = TimeSpan.FromTicks(1);
    private static readonly JobFailure _failure = ConformanceJobs.Failure;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task EmptyStore_CountsEveryStateAsZero_AtTheStoresTime()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);

        var counts = await store.GetJobCountsAsync(_window, Ct);

        counts.ByState.Keys.Should().BeEquivalentTo(Enum.GetValues<JobState>(), "a missing state never stands for none");
        counts.ByState.Values.Should().AllSatisfy(count => count.Should().Be(0));
        (counts.Succeeded, counts.FailedAttempts).Should().Be((0L, 0L));
        (counts.At, counts.Window).Should().Be((ConformanceTime.Start, _window));
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task JobsInEveryState_AreEachCountedInTheirState()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        var store = new InMemoryJobStore(clock);
        var states = Enum.GetValues<JobState>();

        // A different number of jobs in each state, so a count read from another state shows.
        for (var i = 0; i < states.Length; i++)
        {
            for (var n = 0; n <= i; n++)
            {
                await InStateAsync(store, clock, states[i]);
            }
        }

        var counts = await ((IJobStore)store).GetJobCountsAsync(_window, Ct);

        foreach (var (state, i) in states.Select((s, i) => (s, i)))
        {
            counts.ByState[state].Should().Be(i + 1, "{0} jobs were moved to {1}", i + 1, state);
        }
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task Succeeded_CountsTheTransitionsIntoSucceeded_InsideTheWindow_AndOneExactlyAtItsStartIsOut()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        var store = new InMemoryJobStore(clock);
        await InStateAsync(store, clock, JobState.Succeeded);
        var succeededAt = clock.Now;

        (await CountsAtAsync(succeededAt)).Should().Be(1, "the store's time itself is in the window");
        (await CountsAtAsync(succeededAt + _window - _tick)).Should().Be(1, "still later than the window's start");
        (await CountsAtAsync(succeededAt + _window)).Should().Be(0, "exactly at the window's start is out");
        (await CountsAtAsync(succeededAt - _tick)).Should().Be(0, "a transition later than the store's time is out");

        async Task<long> CountsAtAsync(DateTimeOffset at)
        {
            clock.Now = at;
            return (await ((IJobStore)store).GetJobCountsAsync(_window, Ct)).Succeeded;
        }
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task Succeeded_CountsTransitions_SoAJobRequeuedAndRunAgainCountsTwice_WhateverStateItIsInNow()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var id = await InStateAsync((InMemoryJobStore)store, clock, JobState.Succeeded);
        (await store.RequeueJobAsync(id, "operator", JobState.Succeeded, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        var claimed = (await store.ClaimJobAsync(new JobClaim("node-a", [store.Job(id).Queue], ["PlainJob"], _lease), Ct))!;
        (await store.MarkJobSucceededAsync(id, claimed.LeaseToken, "node-a", null, null, Ct)).Should().NotBeNull();
        (await store.RequeueJobAsync(id, "operator", JobState.Succeeded, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);

        var counts = await store.GetJobCountsAsync(_window, Ct);

        counts.Succeeded.Should().Be(2);
        counts.ByState[JobState.Enqueued].Should().Be(1);
        counts.ByState[JobState.Succeeded].Should().Be(0);
    }

    public static TheoryData<JobTransitionReason> FailedAttemptReasons =>
    [
        JobTransitionReason.Failed,
        JobTransitionReason.AttemptsExhausted,
        JobTransitionReason.RetryDeclined,
        JobTransitionReason.PermanentFailure,
        JobTransitionReason.Timeout,
        JobTransitionReason.InlineFailure,
        JobTransitionReason.Interrupted,
    ];

    [Theory]
    [MemberData(nameof(FailedAttemptReasons))]
    [Trait("Req", "REQ-307")]
    public async Task FailedAttempts_CountsAnAttemptEndedFor(JobTransitionReason reason)
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: 5), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], _lease), Ct))!;
        if (reason == JobTransitionReason.Interrupted)
        {
            clock.Now += _lease + _tick;
            (await store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Should().ContainSingle();
        }
        else
        {
            var retryDelay = reason is JobTransitionReason.Failed or JobTransitionReason.Timeout ? TimeSpan.FromHours(1) : (TimeSpan?)null;
            (await store.MarkJobFailedAsync(id, claimed.LeaseToken, "node-a", _failure, retryDelay, reason, null, Ct)).Should().NotBeNull();
        }

        store.History(id)[^1].Reason.Should().Be(reason, "the attempt ended for that reason");

        var counts = await store.GetJobCountsAsync(_window, Ct);

        (counts.FailedAttempts, counts.Succeeded).Should().Be((1L, 0L));
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task FailedAttempts_LeavesOutAttemptsGivenBackAtShutdown_Cancellations_AndEveryOtherTransition()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        var memory = new InMemoryJobStore(clock);
        IJobStore store = memory;

        // Created, claimed, given back at shutdown, claimed again and cancelled while it ran.
        var shutdown = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "a"), "client", Ct)).JobId;
        var first = (await store.ClaimJobAsync(new JobClaim("node-a", ["a"], ["PlainJob"], _lease), Ct))!;
        (await store.ReleaseJobAsync(shutdown, first.LeaseToken, "node-a", Ct)).Should().BeTrue();
        var second = (await store.ClaimJobAsync(new JobClaim("node-a", ["a"], ["PlainJob"], _lease), Ct))!;
        (await store.CancelJobAsync(shutdown, "operator", Ct))!.Changed.Should().BeTrue();
        (await store.MarkJobCancelledAsync(shutdown, second.LeaseToken, "node-a", null, null, Ct)).Should().NotBeNull();

        // Cancelled before it ran, then requeued; scheduled and promoted; parked Unroutable and returned.
        await InStateAsync(memory, clock, JobState.Cancelled);
        var promoted = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "b", delay: TimeSpan.FromSeconds(1)), "client", Ct)).JobId;
        clock.Now += TimeSpan.FromSeconds(1);
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().Equal(promoted);
        (await store.RequeueJobAsync(shutdown, "operator", JobState.Cancelled, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        var parked = await InStateAsync(memory, clock, JobState.Unroutable);
        (await store.ReturnUnroutableJobsAsync(new NodeHeartbeat("node-b", ["Orphan"]), 10, Ct)).Should().Equal(parked);

        var reasons = memory.ListJobs().SelectMany(j => store.History(j.Id)).Select(t => t.Reason).ToHashSet();
        reasons.Should().Contain([JobTransitionReason.Shutdown, JobTransitionReason.Cancelled, JobTransitionReason.Requeued,
            JobTransitionReason.Promoted, JobTransitionReason.Unroutable, JobTransitionReason.HandlerRegistered], "the test covers them");
        clock.Now += TimeSpan.FromSeconds(1);

        var counts = await store.GetJobCountsAsync(TimeSpan.FromDays(1), Ct);

        (counts.FailedAttempts, counts.Succeeded).Should().Be((0L, 0L));
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task FailedAttempts_IsInTheSameWindowAsSucceeded()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        var store = new InMemoryJobStore(clock);
        await InStateAsync(store, clock, JobState.DeadLettered);
        var failedAt = clock.Now;

        clock.Now = failedAt + _window - _tick;
        (await ((IJobStore)store).GetJobCountsAsync(_window, Ct)).FailedAttempts.Should().Be(1);
        clock.Now = failedAt + _window;
        (await ((IJobStore)store).GetJobCountsAsync(_window, Ct)).FailedAttempts.Should().Be(0, "exactly at the window's start is out");
        (await ((IJobStore)store).GetJobCountsAsync(_window + _tick, Ct)).FailedAttempts.Should().Be(1, "a longer window reaches it");
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task AWindowLongerThanTheWholeHistory_CountsAllOfIt()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        var store = new InMemoryJobStore(clock);
        await InStateAsync(store, clock, JobState.Succeeded);
        await InStateAsync(store, clock, JobState.DeadLettered);

        var counts = await ((IJobStore)store).GetJobCountsAsync(TimeSpan.MaxValue, Ct);

        (counts.Succeeded, counts.FailedAttempts, counts.Window).Should().Be((1L, 1L, TimeSpan.MaxValue));
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task ARemovedJob_IsNoLongerCounted_NorItsHistory()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var id = await InStateAsync((InMemoryJobStore)store, clock, JobState.Succeeded);

        (await store.DeleteJobAsync(id, "operator", Ct)).Should().NotBeNull();
        var counts = await store.GetJobCountsAsync(_window, Ct);

        (counts.ByState[JobState.Succeeded], counts.Succeeded).Should().Be((0L, 0L));
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task Counting_ChangesNothing()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        var store = new InMemoryJobStore(clock);
        foreach (var state in Enum.GetValues<JobState>())
        {
            await InStateAsync(store, clock, state);
        }

        var before = store.ListJobs().Select(j => (j.Id, j.State, store.History(j.Id).Count)).ToList();

        await ((IJobStore)store).GetJobCountsAsync(_window, Ct);

        store.ListJobs().Select(j => (j.Id, j.State, store.History(j.Id).Count)).Should().Equal(before);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    [Trait("Req", "REQ-307")]
    public async Task AWindowThatIsNotPositive_IsRefused(long ticks)
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));

        var count = () => store.GetJobCountsAsync(TimeSpan.FromTicks(ticks), Ct);

        await count.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("window");
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task ACancelledCall_Throws()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var count = () => store.GetJobCountsAsync(_window, cancelled.Token);

        await count.Should().ThrowAsync<OperationCanceledException>();
    }

    private static Task<JobId> InStateAsync(InMemoryJobStore memory, ManualClock clock, JobState state) =>
        MemoryJobs.InStateAsync(memory, state, d => clock.Now += d);
}
