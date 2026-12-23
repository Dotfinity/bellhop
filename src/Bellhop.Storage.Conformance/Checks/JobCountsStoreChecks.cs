using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The job counts the dashboard's overview reads, checked the same way on every store: every state's count, and the
/// successes and failed attempts of the window before the store's time.
/// </summary>
internal static class JobCountsStoreChecks
{
    private static readonly TimeSpan _window = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task AnEmptyStore_CountsEveryStateAsZero_AtTheStoresTimeAsync(QueryStore store)
    {
        var before = await store.Store.GetUtcNowAsync(Ct);
        var counts = await store.Store.GetJobCountsAsync(_window, Ct);
        var call = StoreTimeWindow.Between(before, await store.Store.GetUtcNowAsync(Ct), store.Conformance.ClockStepBack);

        counts.ByState.Keys.Should().BeEquivalentTo(Enum.GetValues<JobState>(), "a missing state never stands for none");
        counts.ByState.Values.Should().AllSatisfy(count => count.Should().Be(0));
        (counts.Succeeded, counts.FailedAttempts, counts.Window).Should().Be((0L, 0L, _window));
        counts.At.Should().BeOnOrAfter(call.Earliest).And.BeOnOrBefore(call.Latest);
    }

    public static async Task JobsInEveryState_AreEachCountedInTheirStateAsync(QueryStore store)
    {
        // A different number of jobs in each state, so a count read from another state shows.
        var expected = Enum.GetValues<JobState>().Select((state, i) => (state, Count: i + 1)).ToDictionary(e => e.state, e => e.Count);

        // First, as marking them passes time and takes every enqueued job.
        await MarkedUnroutableAsync(store, expected[JobState.Unroutable]);
        JobId? enqueued = null;
        foreach (var (state, count) in expected.Where(e => e.Key is not (JobState.Unroutable or JobState.Awaiting)))
        {
            for (var n = 0; n < count; n++)
            {
                var id = await store.CreateAsync(state);
                enqueued = state == JobState.Enqueued ? id : enqueued;
            }
        }

        for (var n = 0; n < expected[JobState.Awaiting]; n++)
        {
            (await store.Store.CreateContinuationAsync(
                new NewJob("PlainJob", QueryStore.Payload, "default", parentId: enqueued), ContinuationCondition.OnSuccess, "client", Ct)).Should().NotBeNull();
        }

        var counts = await SettledCountsAsync(store);

        counts.ByState.Should().BeEquivalentTo(expected.ToDictionary(e => e.Key, e => (long)e.Value));
        counts.Succeeded.Should().Be(expected[JobState.Succeeded]);
        counts.FailedAttempts.Should().Be(expected[JobState.Failed] + expected[JobState.DeadLettered]);
    }

    /// <summary>
    /// Counts with windows that end a resolution short of a success and of a failed attempt, exactly at them, and a
    /// resolution past them, and judges each by the time the counts carry. On a clock that stands still between calls the
    /// middle window starts exactly at the transition; on one that runs, every window has moved past it by then, and only
    /// the wide and narrow windows tell the two sides apart.
    /// </summary>
    public static async Task TheWindow_HoldsTransitionsLaterThanItsStart_SoOneExactlyAtItsStartIsOutAsync(QueryStore store)
    {
        var succeeded = await store.CreateAsync(JobState.Succeeded);
        var failed = await store.CreateAsync(JobState.DeadLettered);
        await store.PassTimeAsync(TimeSpan.FromMinutes(2));
        var succeededAt = (await store.Store.GetJobHistoryAsync(succeeded, Ct))![^1].At;
        var failedAt = (await store.Store.GetJobHistoryAsync(failed, Ct))![^1].At;

        foreach (var at in new[] { succeededAt, failedAt })
        {
            foreach (var offset in new[] { -TimeSpan.FromMinutes(1), -store.Conformance.TimeResolution, TimeSpan.Zero, store.Conformance.TimeResolution, TimeSpan.FromMinutes(1) })
            {
                var window = await store.Store.GetUtcNowAsync(Ct) - at + offset;

                var counts = await store.Store.GetJobCountsAsync(window, Ct);

                var start = counts.At - window;
                (counts.Succeeded, counts.FailedAttempts).Should().Be(
                    (succeededAt > start ? 1L : 0L, failedAt > start ? 1L : 0L),
                    "the window starts at {0:O}, the success is at {1:O} and the failed attempt at {2:O}", start, succeededAt, failedAt);
            }
        }

        var wide = await store.Store.GetJobCountsAsync(TimeSpan.FromMinutes(5), Ct);
        (wide.Succeeded, wide.FailedAttempts).Should().Be((1L, 1L));
        var narrow = await store.Store.GetJobCountsAsync(TimeSpan.FromSeconds(30), Ct);
        (narrow.Succeeded, narrow.FailedAttempts).Should().Be((0L, 0L));
    }

    public static async Task Succeeded_CountsTransitions_SoAJobRequeuedAndRunAgainCountsTwice_WhateverStateItIsInNowAsync(QueryStore store)
    {
        var id = await store.CreateAsync(JobState.Succeeded);
        await RequeueAsync(store.Store, id, JobState.Succeeded);
        await ConformanceJobs.EndRunAsync(
            store.Store, await ConformanceJobs.ClaimByIdAsync(store.Store, id, QueryStore.Node, QueryStore.Lease), JobState.Succeeded, QueryStore.Node);
        await RequeueAsync(store.Store, id, JobState.Succeeded);

        var counts = await SettledCountsAsync(store);

        (counts.Succeeded, counts.ByState[JobState.Enqueued], counts.ByState[JobState.Succeeded]).Should().Be((2L, 1L, 0L));
    }

    public static async Task FailedAttempts_CountsAnAttemptEndedForAsync(QueryStore store, JobTransitionReason reason)
    {
        var id = await store.CreateAsync();
        var claimed = await ConformanceJobs.ClaimByIdAsync(store.Store, id, QueryStore.Node, QueryStore.Lease);
        if (reason == JobTransitionReason.Interrupted)
        {
            await store.Conformance.ExpireLeaseAsync(id, Ct);
            (await store.Store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Should().ContainSingle();
        }
        else
        {
            var retryDelay = reason is JobTransitionReason.Failed or JobTransitionReason.Timeout ? TimeSpan.FromHours(1) : (TimeSpan?)null;
            (await store.Store.EndRunAsync(id, claimed.LeaseToken, QueryStore.Node, RunOutcome.Failed(ConformanceJobs.Failure, retryDelay, reason), Ct))
                .Should().NotBeNull();
        }

        (await store.Store.GetJobHistoryAsync(id, Ct))![^1].Reason.Should().Be(reason, "the attempt ended for that reason");

        var counts = await SettledCountsAsync(store);

        (counts.FailedAttempts, counts.Succeeded).Should().Be((1L, 0L));
    }

    public static async Task FailedAttempts_LeavesOutAttemptsGivenBackAtShutdown_Cancellations_AndEveryOtherTransitionAsync(QueryStore view)
    {
        var store = view.Store;

        // Parked Unroutable and returned.
        var parked = await MarkedUnroutableAsync(view, 1);
        var heartbeat = new NodeHeartbeat("node-b", ["PlainJob"]);
        await store.RecordHeartbeatAsync(heartbeat, Ct);
        (await store.ReturnUnroutableJobsAsync(heartbeat, 10, Ct)).Should().Equal(parked);

        // Claimed, given back at shutdown, claimed again, cancelled while it ran, and requeued.
        var shutdown = await view.CreateAsync();
        var first = await ConformanceJobs.ClaimByIdAsync(store, shutdown, QueryStore.Node, QueryStore.Lease);
        (await store.EndRunAsync(shutdown, first.LeaseToken, QueryStore.Node, RunOutcome.HandedBack, Ct)).Should().NotBeNull();
        var second = await ConformanceJobs.ClaimByIdAsync(store, shutdown, QueryStore.Node, QueryStore.Lease);
        (await store.CancelJobAsync(shutdown, "operator", Ct))!.Changed.Should().BeTrue();
        (await store.EndRunAsync(shutdown, second.LeaseToken, QueryStore.Node, RunOutcome.Cancelled(), Ct)).Should().NotBeNull();
        await RequeueAsync(store, shutdown, JobState.Cancelled);

        // Cancelled before it ran; scheduled and promoted.
        await view.CreateAsync(JobState.Cancelled);
        var promoted = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromMinutes(1)), "client", Ct)).JobId;
        await view.PassTimeAsync(TimeSpan.FromMinutes(2));
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().Equal(promoted);

        var reasons = new HashSet<JobTransitionReason>();
        foreach (var job in await view.AllJobsAsync())
        {
            reasons.UnionWith((await store.GetJobHistoryAsync(job.Id, Ct))!.Select(t => t.Reason));
        }

        reasons.Should().Contain(
            [
                JobTransitionReason.Shutdown, JobTransitionReason.Cancelled, JobTransitionReason.Requeued,
                JobTransitionReason.Promoted, JobTransitionReason.Unroutable, JobTransitionReason.HandlerRegistered,
            ],
            "the check covers them");

        var counts = await SettledCountsAsync(view, TimeSpan.FromDays(1));

        (counts.FailedAttempts, counts.Succeeded).Should().Be((0L, 0L));
    }

    public static async Task AWindowLongerThanTheWholeHistory_CountsAllOfItAsync(QueryStore store)
    {
        await store.CreateAsync(JobState.Succeeded);
        await store.CreateAsync(JobState.DeadLettered);
        await store.PassTimeAsync(TimeSpan.FromDays(50 * 365));

        var counts = await store.Store.GetJobCountsAsync(TimeSpan.MaxValue, Ct);

        (counts.Succeeded, counts.FailedAttempts, counts.Window).Should().Be((1L, 1L, TimeSpan.MaxValue));
    }

    public static async Task ARemovedJob_IsNoLongerCounted_NorItsHistoryAsync(QueryStore store)
    {
        var removed = await store.CreateAsync(JobState.Succeeded);
        await store.CreateAsync(JobState.Succeeded);

        (await store.Store.DeleteJobAsync(removed, "operator", Ct)).Should().NotBeNull();
        var counts = await SettledCountsAsync(store);

        (counts.ByState[JobState.Succeeded], counts.Succeeded).Should().Be((1L, 1L), "the other success is counted");
    }

    public static async Task Counting_ChangesNothingAsync(QueryStore store)
    {
        foreach (var state in Enum.GetValues<JobState>())
        {
            await store.CreateAsync(state);
        }

        var before = await SnapshotAsync(store);

        await store.Store.GetJobCountsAsync(_window, Ct);

        (await SnapshotAsync(store)).Should().BeEquivalentTo(before, o => o.WithStrictOrdering());
    }

    public static async Task AWindowThatIsNotPositive_IsRefusedAsync(QueryStore store, long ticks) =>
        await FluentActions.Awaiting(() => store.Store.GetJobCountsAsync(TimeSpan.FromTicks(ticks), Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("window");

    public static async Task ACancelledCall_ThrowsAsync(QueryStore store)
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.Store.GetJobCountsAsync(_window, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>
    /// Counts what earlier calls just recorded, over a window long enough to hold it. On a clock that can step back, the
    /// latest of it could otherwise lie past the time the counts are read at.
    /// </summary>
    private static async Task<JobCounts> SettledCountsAsync(QueryStore store, TimeSpan? window = null)
    {
        await StepBackPass.RunAsync(store.Conformance.ClockStepBack, store.PassTimeAsync);
        return await store.Store.GetJobCountsAsync(window ?? _window, Ct);
    }

    /// <summary>Creates jobs, which must be the only enqueued ones, and marks them Unroutable through the store's sweep.</summary>
    private static async Task<IReadOnlyList<JobId>> MarkedUnroutableAsync(QueryStore store, int count)
    {
        var ids = new List<JobId>();
        for (var n = 0; n < count; n++)
        {
            ids.Add(await store.CreateAsync());
        }

        // Two minutes outlast both the minute a job may wait and the minute after which a silent node counts as gone.
        await store.PassTimeAsync(TimeSpan.FromMinutes(2));
        var minute = TimeSpan.FromMinutes(1);
        (await store.Store.MarkUnroutableJobsAsync(minute, minute, 100, "sweeper", Ct)).Select(j => j.Id).Should().BeEquivalentTo(ids);
        return ids;
    }

    private static async Task RequeueAsync(IJobStore store, JobId id, JobState from) =>
        (await store.RequeueJobAsync(id, "operator", from, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);

    private static async Task<IReadOnlyList<(JobInfo Job, IReadOnlyList<JobTransition> History)>> SnapshotAsync(QueryStore store)
    {
        var jobs = new List<(JobInfo, IReadOnlyList<JobTransition>)>();
        foreach (var job in await store.AllJobsAsync())
        {
            jobs.Add((job, (await store.Store.GetJobHistoryAsync(job.Id, Ct))!));
        }

        return jobs;
    }
}
