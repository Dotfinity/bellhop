using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Promotion checked the same way on every store: each store's tests call these with a store of its own, empty and with
/// its schema in place. A promotion moves the due scheduled jobs and retries, each once however many nodes promote at
/// once, and reports how soon the next one falls due: the earliest scheduledAt of a Scheduled job, or retryAt of a Failed
/// one, later than the store's time and not later than that time plus the look-ahead, measured from the time the call
/// read.
/// </summary>
/// <remarks>
/// The suite cannot read the time a promotion reads, so a check reads the store's time just before and just after the
/// call, and the reported time must lie between the due time less each, widened by the store's ClockStepBack
/// (<see cref="StoreTimeWindow"/>). On a clock that only <c>PassTimeAsync</c> moves the two are the same, and the check
/// is exact. A look-ahead that ends exactly at a job's due time is taken from what an earlier call reported, so on such
/// a clock it ends there exactly, and on a clock that moves it ends there or later.
/// </remarks>
internal static class PromotionStoreChecks
{
    public const string Name = "PlainJob";

    /// <summary>The queue every check's jobs wait in.</summary>
    public const string Queue = "promoted";

    /// <summary>The node every check's promotions are made by, unless a race names its callers.</summary>
    public const string Promoter = "promoter";

    public const string Client = "client";

    public const string Runner = "runner";

    /// <summary>A lease no check outlasts.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(10);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task NothingScheduledOrFailed_ReportsNoNextDueTime_HoweverFarItLooksAsync(IJobStore store)
    {
        foreach (var lookAhead in new[] { TimeSpan.FromSeconds(1), TimeSpan.FromDays(1), TimeSpan.MaxValue })
        {
            var promotion = await store.PromoteDueJobsAsync(100, lookAhead, Promoter, Ct);
            (promotion.Promoted.Count, promotion.NextDueIn).Should().Be((0, (TimeSpan?)null), "an empty store has nothing to fall due, looking {0} ahead", lookAhead);
        }

        await store.CreateJobAsync(Job(), Client, Ct);
        var running = await CreateAsync(store);
        (await store.ClaimJobByIdAsync(running, Runner, Lease, Ct)).Claimed.Should().NotBeNull();

        (await store.PromoteDueJobsAsync(100, TimeSpan.MaxValue, Promoter, Ct)).NextDueIn
            .Should().BeNull("an enqueued and a processing job are neither scheduled nor waiting for a retry");
    }

    public static async Task TheNextDueTime_IsTheTimeUntilTheEarliestScheduledJob_ByTheStoresClockAsync(IJobStore store, TimeSpan clockStepBack)
    {
        await ScheduledAsync(store, TimeSpan.FromSeconds(40));
        var (earliest, _) = await ScheduledAsync(store, TimeSpan.FromSeconds(20));
        await ScheduledAsync(store, TimeSpan.FromSeconds(30));
        await ScheduledAsync(store, TimeSpan.FromHours(2));

        var (promotion, window) = await TimedPromotionAsync(store, clockStepBack, TimeSpan.FromMinutes(1));

        promotion.Promoted.Should().BeEmpty("no job is due yet");
        ShouldFallDueAt(promotion.NextDueIn, await DueAtAsync(store, earliest), window, "the job scheduled 20 s ahead is the earliest");
    }

    public static async Task TheNextDueTime_IsTheEarlierOfTheNextScheduledJobAndTheNextRetryAsync(IJobStore store, TimeSpan clockStepBack, bool retryFirst)
    {
        var (scheduled, _) = await ScheduledAsync(store, TimeSpan.FromSeconds(retryFirst ? 40 : 20));
        var (retried, _) = await FailedAsync(store, TimeSpan.FromSeconds(retryFirst ? 20 : 40));
        var earlier = retryFirst ? retried : scheduled;

        var (promotion, window) = await TimedPromotionAsync(store, clockStepBack, TimeSpan.FromMinutes(1));

        promotion.Promoted.Should().BeEmpty();
        ShouldFallDueAt(promotion.NextDueIn, await DueAtAsync(store, earlier), window, retryFirst ? "the retry comes first" : "the scheduled job comes first");
    }

    public static async Task DueJobs_ArePromoted_AndTheNextDueTime_IsTheEarliestNotYetDue_AlsoOnceTheyHaveMovedAsync(ConformanceStore s)
    {
        var store = s.Store;
        var (dueScheduled, _) = await ScheduledAsync(store, TimeSpan.FromMinutes(1));
        var (dueRetry, _) = await FailedAsync(store, TimeSpan.FromMinutes(1));
        var (next, _) = await ScheduledAsync(store, TimeSpan.FromMinutes(10));
        await FailedAsync(store, TimeSpan.FromMinutes(20));

        await s.PassTimeAsync(TimeSpan.FromMinutes(2), Ct);
        var nextDueAt = await DueAtAsync(store, next);
        var (promotion, window) = await TimedPromotionAsync(store, s.ClockStepBack, TimeSpan.FromHours(1));

        promotion.Promoted.Should().BeEquivalentTo([dueScheduled, dueRetry], "both were due once two minutes had passed");
        ShouldFallDueAt(promotion.NextDueIn, nextDueAt, window, "the job scheduled ten minutes ahead is the earliest not yet due");

        (promotion, window) = await TimedPromotionAsync(store, s.ClockStepBack, TimeSpan.FromHours(1));
        promotion.Promoted.Should().BeEmpty("each due job moved once");
        ShouldFallDueAt(promotion.NextDueIn, nextDueAt, window, "the jobs that moved no longer count");
    }

    public static async Task AFullBatch_LeavesJobsDue_AndEachCallStillReportsTheEarliestNotYetDueAsync(ConformanceStore s)
    {
        var store = s.Store;
        var due = new List<JobId>();
        for (var i = 0; i < 3; i++)
        {
            due.Add((await ScheduledAsync(store, TimeSpan.FromMinutes(1))).Id);
        }

        var (next, _) = await ScheduledAsync(store, TimeSpan.FromMinutes(10));
        await s.PassTimeAsync(TimeSpan.FromMinutes(2), Ct);
        var nextDueAt = await DueAtAsync(store, next);

        var moved = new List<JobId>();
        for (var call = 1; call <= due.Count; call++)
        {
            var (promotion, window) = await TimedPromotionAsync(store, s.ClockStepBack, TimeSpan.FromHours(1), maxCount: 1);
            promotion.Promoted.Should().HaveCount(1, "call {0} moves one of the due jobs", call);
            moved.AddRange(promotion.Promoted);
            ShouldFallDueAt(promotion.NextDueIn, nextDueAt, window, "the due jobs a full batch leaves are not the next due, call {0}", call);
        }

        moved.Should().BeEquivalentTo(due);
        (await store.PromoteDueJobsAsync(1, TimeSpan.FromHours(1), Promoter, Ct)).Promoted.Should().BeEmpty();
    }

    public static async Task JobsDueExactlyAtTheStoresTime_ArePromoted_AndThoseAFullBatchLeaves_AreNeverTheNextDueAsync(ConformanceStore s)
    {
        var store = s.Store;
        var due = new List<JobId>
        {
            (await ScheduledAsync(store, TimeSpan.FromMinutes(1))).Id,
            (await FailedAsync(store, TimeSpan.FromMinutes(1))).Id,
            (await ScheduledAsync(store, TimeSpan.FromMinutes(1))).Id,
        };
        var (next, _) = await ScheduledAsync(store, TimeSpan.FromMinutes(10));

        // On a frozen clock the three fall due at the store's time exactly; on one that moves, a moment before it.
        await s.PassTimeAsync(TimeSpan.FromMinutes(1), Ct);
        var nextDueAt = await DueAtAsync(store, next);

        var moved = new List<JobId>();
        for (var call = 1; call <= due.Count; call++)
        {
            var (promotion, window) = await TimedPromotionAsync(store, s.ClockStepBack, TimeSpan.FromHours(1), maxCount: 1);
            promotion.Promoted.Should().HaveCount(1, "call {0} moves one of the jobs due at the store's time", call);
            moved.AddRange(promotion.Promoted);
            ShouldFallDueAt(promotion.NextDueIn, nextDueAt, window, "a job due at the store's time is due, not next, call {0}", call);
        }

        moved.Should().BeEquivalentTo(due);
        (await store.GetJobAsync(next, Ct))!.State.Should().Be(JobState.Scheduled);
    }

    public static async Task TheLookAhead_ReachesAJobDueAtItsEndExactly_AndNoneBeyondItAsync(ConformanceStore s, bool retry)
    {
        var store = s.Store;
        var (id, _) = retry ? await FailedAsync(store, TimeSpan.FromSeconds(30)) : await ScheduledAsync(store, TimeSpan.FromSeconds(30));

        (await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(10), Promoter, Ct)).NextDueIn
            .Should().BeNull("the job falls due 30 s ahead, beyond a look-ahead of 10 s");
        var (first, window) = await TimedPromotionAsync(store, s.ClockStepBack, TimeSpan.FromMinutes(1));
        ShouldFallDueAt(first.NextDueIn, await DueAtAsync(store, id), window, "the job is within a minute");
        var untilDue = first.NextDueIn!.Value;

        // The store's time has gone back at most ClockStepBack since that call, so a look-ahead of what it reported and
        // that much more ends at the due time or later, and one a resolution step shorter than what it reported ends
        // before it while the time stands still.
        var reach = untilDue + s.ClockStepBack;
        (await store.PromoteDueJobsAsync(100, reach, Promoter, Ct)).NextDueIn
            .Should().NotBeNull("a job due exactly at the end of the look-ahead is within it")
            .And.BeLessThanOrEqualTo(reach);
        var shorter = untilDue - s.TimeResolution;
        if ((await store.PromoteDueJobsAsync(100, shorter, Promoter, Ct)).NextDueIn is { } reported)
        {
            reported.Should().BeLessThanOrEqualTo(shorter, "a job is reported only within the look-ahead, so this one only once the store's time has moved on");
        }

        (await store.GetJobAsync(id, Ct))!.State.Should().Be(retry ? JobState.Failed : JobState.Scheduled, "reporting a job moves nothing");
    }

    public static async Task TheLongestLookAhead_ReportsTheEarliestJob_HoweverFarAheadItIsAsync(IJobStore store, TimeSpan clockStepBack)
    {
        await ScheduledAsync(store, TimeSpan.FromDays(400));
        (await store.PromoteDueJobsAsync(100, TimeSpan.MaxValue, Promoter, Ct)).NextDueIn
            .Should().BeGreaterThanOrEqualTo(TimeSpan.FromDays(399), "a look-ahead of TimeSpan.MaxValue reaches past every due time a store keeps");

        await ScheduledAsync(store, TimeSpan.FromHours(3));
        var (earliest, _) = await FailedAsync(store, TimeSpan.FromHours(2));
        var (promotion, window) = await TimedPromotionAsync(store, clockStepBack, TimeSpan.MaxValue);

        promotion.Promoted.Should().BeEmpty();
        ShouldFallDueAt(promotion.NextDueIn, await DueAtAsync(store, earliest), window, "the retry two hours ahead is the earliest");
    }

    public static async Task ALookAheadOfZeroOrLess_IsRefused_AndPromotesNothingAsync(ConformanceStore s)
    {
        var store = s.Store;
        var (due, _) = await ScheduledAsync(store, TimeSpan.FromMinutes(1));
        await s.PassTimeAsync(TimeSpan.FromMinutes(2), Ct);

        foreach (var lookAhead in new[] { TimeSpan.Zero, TimeSpan.FromTicks(-1), TimeSpan.FromMinutes(-1), TimeSpan.MinValue })
        {
            await FluentActions.Awaiting(() => store.PromoteDueJobsAsync(100, lookAhead, Promoter, Ct))
                .Should().ThrowAsync<ArgumentOutOfRangeException>("a look-ahead of {0} reaches no later time", lookAhead);
        }

        (await store.GetJobAsync(due, Ct))!.State.Should().Be(JobState.Scheduled, "a refused call moves nothing");
        (await store.PromoteDueJobsAsync(100, TimeSpan.FromTicks(1), Promoter, Ct)).Promoted.Should().Equal(due);
    }

    public static async Task CancelledRequeuedFinishedAndDeletedJobs_DoNotCount_ThoughTheirTimesAreAheadAsync(IJobStore store, TimeSpan clockStepBack)
    {
        var (cancelledScheduled, _) = await ScheduledAsync(store, TimeSpan.FromSeconds(20));
        (await store.CancelJobAsync(cancelledScheduled, Client, Ct))!.Job.State.Should().Be(JobState.Cancelled);
        var (cancelledRetry, _) = await FailedAsync(store, TimeSpan.FromSeconds(22));
        (await store.CancelJobAsync(cancelledRetry, Client, Ct))!.Job.State.Should().Be(JobState.Cancelled);

        // A cancelled scheduled job requeued keeps its scheduledAt, still ahead, while it is enqueued, running or done.
        var enqueued = await RequeuedAheadAsync(store, TimeSpan.FromSeconds(24));
        var processing = await RequeuedAheadAsync(store, TimeSpan.FromSeconds(26));
        (await store.ClaimJobByIdAsync(processing, Runner, Lease, Ct)).Claimed.Should().NotBeNull();
        var succeeded = await RequeuedAheadAsync(store, TimeSpan.FromSeconds(28));
        var claim = (await store.ClaimJobByIdAsync(succeeded, Runner, Lease, Ct)).Claimed!;
        (await store.MarkJobSucceededAsync(succeeded, claim.LeaseToken, Runner, null, Ct)).Should().NotBeNull();

        var (deletedScheduled, _) = await ScheduledAsync(store, TimeSpan.FromSeconds(30));
        (await store.DeleteJobAsync(deletedScheduled, Client, Ct)).Should().NotBeNull();
        var (deletedRetry, _) = await FailedAsync(store, TimeSpan.FromSeconds(32));
        (await store.DeleteJobAsync(deletedRetry, Client, Ct)).Should().NotBeNull();

        (await store.GetJobAsync(enqueued, Ct))!.State.Should().Be(JobState.Enqueued);
        var none = await store.PromoteDueJobsAsync(100, TimeSpan.FromHours(1), Promoter, Ct);
        (none.Promoted.Count, none.NextDueIn).Should().Be((0, (TimeSpan?)null), "no job is scheduled or waiting for a retry");

        var (counted, _) = await ScheduledAsync(store, TimeSpan.FromMinutes(2));
        var (promotion, window) = await TimedPromotionAsync(store, clockStepBack, TimeSpan.FromHours(1));
        ShouldFallDueAt(promotion.NextDueIn, await DueAtAsync(store, counted), window, "the scheduled job two minutes ahead is the only one that counts");
    }

    /// <summary>
    /// Each round, scheduled jobs and retries fall due, and <paramref name="callers"/> callers spread over
    /// <paramref name="nodes"/> start at once and promote a few at a time until nothing more moves: each due job moves
    /// exactly once, recorded once, no call reports a next due time other than the one job still ahead, and a call once
    /// the race is over reports that one.
    /// </summary>
    public static async Task RacingPromotions_MoveEachDueJobOnce_AndEachReportsTheJobStillAheadAsync(
        ConformanceStore s, IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = nodes[0];
        var lookAhead = TimeSpan.FromDays(2);
        var (ahead, _) = await ScheduledAsync(store, TimeSpan.FromDays(1));
        for (var round = 0; round < rounds; round++)
        {
            var due = new List<JobId>();
            for (var i = 0; i < 6; i++)
            {
                due.Add((await ScheduledAsync(store, TimeSpan.FromMinutes(1))).Id);
                due.Add((await FailedAsync(store, TimeSpan.FromMinutes(1))).Id);
            }

            await s.PassTimeAsync(TimeSpan.FromMinutes(2), Ct);
            var before = await store.GetUtcNowAsync(Ct);
            var answers = await RaceGate.RunAsync(
                callers,
                async c =>
                {
                    var calls = new List<JobPromotion>();
                    JobPromotion promotion;
                    do
                    {
                        promotion = await nodes[c % nodes.Count].PromoteDueJobsAsync(2, lookAhead, $"promoter-{c}", Ct);
                        calls.Add(promotion);
                    }
                    while (promotion.Promoted.Count > 0);

                    return calls;
                });

            var window = StoreTimeWindow.Between(before, await store.GetUtcNowAsync(Ct), s.ClockStepBack);
            var aheadAt = await DueAtAsync(store, ahead);
            var calls = answers.SelectMany(a => a).ToList();
            calls.SelectMany(p => p.Promoted).Should().OnlyHaveUniqueItems("round {0}: no job is promoted twice", round)
                .And.BeEquivalentTo(due, "round {0}: every due job is promoted, and only those", round);
            foreach (var reported in calls.Select(p => p.NextDueIn).OfType<TimeSpan>())
            {
                ShouldFallDueAt(reported, aheadAt, window, "round {0}: only job {1} is still ahead", round, ahead);
            }

            var (settled, settledWindow) = await TimedPromotionAsync(store, s.ClockStepBack, lookAhead);
            settled.Promoted.Should().BeEmpty("round {0}: the racing calls left no due job", round);
            ShouldFallDueAt(settled.NextDueIn, aheadAt, settledWindow, "round {0}: job {1} is still ahead", round, ahead);
            foreach (var id in due)
            {
                (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued, "round {0}: job {1} was due", round, id);
                (await store.GetJobHistoryAsync(id, Ct))!.Count(t => t.Reason == JobTransitionReason.Promoted)
                    .Should().Be(1, "round {0}: the store recorded one promotion of job {1}", round, id);
            }

            (await store.GetJobAsync(ahead, Ct))!.State.Should().Be(JobState.Scheduled, "round {0}", round);
        }
    }

    private static NewJob Job(TimeSpan? delay = null) => new(Name, "{}", Queue, delay: delay);

    private static async Task<JobId> CreateAsync(IJobStore store, TimeSpan? delay = null)
    {
        var creation = await store.CreateJobAsync(Job(delay), Client, Ct);
        creation.Outcome.Should().Be(JobCreationOutcome.Created);
        return creation.JobId;
    }

    /// <summary>A job scheduled <paramref name="delay"/> after the store's time, and when it falls due as the store keeps it.</summary>
    private static async Task<(JobId Id, DateTimeOffset DueAt)> ScheduledAsync(IJobStore store, TimeSpan delay)
    {
        var id = await CreateAsync(store, delay);
        return (id, await DueAtAsync(store, id));
    }

    /// <summary>A job whose first attempt failed, to be retried <paramref name="retryDelay"/> after the store's time.</summary>
    private static async Task<(JobId Id, DateTimeOffset DueAt)> FailedAsync(IJobStore store, TimeSpan retryDelay)
    {
        var id = await CreateAsync(store);
        var claim = (await store.ClaimJobByIdAsync(id, Runner, Lease, Ct)).Claimed;
        claim.Should().NotBeNull("job {0} is enqueued", id);
        (await store.MarkJobFailedAsync(id, claim!.LeaseToken, Runner, _failure, retryDelay, JobTransitionReason.Failed, null, Ct)).Should().NotBeNull();
        return (id, await DueAtAsync(store, id));
    }

    /// <summary>A job scheduled <paramref name="delay"/> ahead, cancelled and requeued, so it is enqueued with its scheduledAt still ahead.</summary>
    private static async Task<JobId> RequeuedAheadAsync(IJobStore store, TimeSpan delay)
    {
        var (id, _) = await ScheduledAsync(store, delay);
        (await store.CancelJobAsync(id, Client, Ct))!.Job.State.Should().Be(JobState.Cancelled);
        (await store.RequeueJobAsync(id, Client, null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        return id;
    }

    /// <summary>When the job falls due as the store holds it now: its scheduledAt while scheduled, its retryAt while failed.</summary>
    private static async Task<DateTimeOffset> DueAtAsync(IJobStore store, JobId id)
    {
        var job = await store.GetJobAsync(id, Ct);
        job.Should().NotBeNull();
        var dueAt = job!.State switch
        {
            JobState.Scheduled => job.ScheduledAt,
            JobState.Failed => job.RetryAt,
            _ => null,
        };
        dueAt.Should().NotBeNull("job {0} is {1}, so it falls due at a time it holds", id, job.State);
        return dueAt!.Value;
    }

    /// <summary>A promotion, with the window of the store's time it took its time in.</summary>
    private static async Task<(JobPromotion Promotion, StoreTimeWindow Window)> TimedPromotionAsync(
        IJobStore store, TimeSpan clockStepBack, TimeSpan lookAhead, int maxCount = 100)
    {
        var before = await store.GetUtcNowAsync(Ct);
        var promotion = await store.PromoteDueJobsAsync(maxCount, lookAhead, Promoter, Ct);
        return (promotion, StoreTimeWindow.Between(before, await store.GetUtcNowAsync(Ct), clockStepBack));
    }

    /// <summary>
    /// The reported time until the next due job is the time from the call's reading of the store's clock, within
    /// <paramref name="window"/>, to <paramref name="dueAt"/>.
    /// </summary>
    private static void ShouldFallDueAt(
        TimeSpan? nextDueIn, DateTimeOffset dueAt, StoreTimeWindow window, string because, params object[] becauseArgs)
    {
        nextDueIn.Should().NotBeNull(because, becauseArgs);
        nextDueIn!.Value.Should().BeGreaterThanOrEqualTo(dueAt - window.Latest, because, becauseArgs)
            .And.BeLessThanOrEqualTo(dueAt - window.Earliest, because, becauseArgs);
    }
}
