using static Bellhop.Storage.Conformance.Checks.PromotionStoreChecks;

namespace Bellhop.Storage.Conformance.Jobs;

/// <summary>
/// Promotion: each due scheduled job and retry moves once however many nodes promote at once, and each call reports how
/// soon the next one of its namespace falls due by the store's clock, within the look-ahead it is given, so a node can
/// promote again then rather than a whole poll later.
/// </summary>
/// <remarks>
/// A check that compares the times the store took from its clock in separate calls asks the store to freeze its time
/// first (<see cref="ConformanceStore.FreezeTimeAsync"/>), so a clock that steps back between two calls cannot fail it.
/// A store that keeps the default, which freezes nothing, runs on its own clock: there the checks bound each reported
/// time by readings of the store's clock taken just before and just after the call, widened by
/// <see cref="ConformanceStore.ClockStepBack"/>.
/// </remarks>
public abstract class PromotionConformance : StoreConformance
{
    /// <summary>Whether a check's job waits for a retry, rather than being scheduled.</summary>
    public static TheoryData<bool> Kinds => new(false, true);

    /// <summary>An empty store, and one with only enqueued and processing jobs, report no next due time however far they look.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "TECH-31")]
    public Task NothingScheduledOrFailed_ReportsNoNextDueTime_HoweverFarItLooks() =>
        FrozenCheckAsync(s => NothingScheduledOrFailed_ReportsNoNextDueTime_HoweverFarItLooksAsync(s.Store));

    /// <summary>The next due time is the time from the store's reading of its clock to the earliest scheduled job.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-105")]
    [Trait("Req", "TECH-31")]
    public Task TheNextDueTime_IsTheTimeUntilTheEarliestScheduledJob_ByTheStoresClock() =>
        FrozenCheckAsync(s => TheNextDueTime_IsTheTimeUntilTheEarliestScheduledJob_ByTheStoresClockAsync(s.Store, s.ClockStepBack));

    /// <summary>The next due time is the earlier of the next scheduled job and the next retry, whichever comes first.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-105")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Kinds), MemberType = typeof(PromotionConformance))]
    public Task TheNextDueTime_IsTheEarlierOfTheNextScheduledJobAndTheNextRetry(bool retryFirst) =>
        FrozenCheckAsync(s => TheNextDueTime_IsTheEarlierOfTheNextScheduledJobAndTheNextRetryAsync(s.Store, s.ClockStepBack, retryFirst));

    /// <summary>
    /// Due jobs are promoted and the next due time is the earliest job not yet due; once they have moved, they no longer
    /// count.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-115")]
    [Trait("Req", "TECH-31")]
    public Task DueJobs_ArePromoted_AndTheNextDueTime_IsTheEarliestNotYetDue_AlsoOnceTheyHaveMoved() =>
        FrozenCheckAsync(DueJobs_ArePromoted_AndTheNextDueTime_IsTheEarliestNotYetDue_AlsoOnceTheyHaveMovedAsync);

    /// <summary>A full batch leaves due jobs behind, and each call still reports the earliest job not yet due, never a due one.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "TECH-31")]
    public Task AFullBatch_LeavesJobsDue_AndEachCallStillReportsTheEarliestNotYetDue() =>
        FrozenCheckAsync(AFullBatch_LeavesJobsDue_AndEachCallStillReportsTheEarliestNotYetDueAsync);

    /// <summary>
    /// Jobs due exactly at the store's time are due: each call promotes one, and reports the job ten minutes ahead as the
    /// next due, never one of those it left.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-105")]
    [Trait("Req", "TECH-31")]
    public Task JobsDueExactlyAtTheStoresTime_ArePromoted_AndThoseAFullBatchLeaves_AreNeverTheNextDue() =>
        FrozenCheckAsync(JobsDueExactlyAtTheStoresTime_ArePromoted_AndThoseAFullBatchLeaves_AreNeverTheNextDueAsync);

    /// <summary>
    /// The look-ahead reaches a job due exactly at its end, and none beyond it: a job further ahead is not reported, nor
    /// one a resolution step beyond its end while the store's time stands still.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Kinds), MemberType = typeof(PromotionConformance))]
    public Task TheLookAhead_ReachesAJobDueAtItsEndExactly_AndNoneBeyondIt(bool retry) =>
        FrozenCheckAsync(s => TheLookAhead_ReachesAJobDueAtItsEndExactly_AndNoneBeyondItAsync(s, retry));

    /// <summary>A look-ahead of TimeSpan.MaxValue works, reaching the earliest job however far ahead it is.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "TECH-31")]
    public Task TheLongestLookAhead_ReportsTheEarliestJob_HoweverFarAheadItIs() =>
        FrozenCheckAsync(s => TheLongestLookAhead_ReportsTheEarliestJob_HoweverFarAheadItIsAsync(s.Store, s.ClockStepBack));

    /// <summary>A look-ahead of zero or less is refused with ArgumentOutOfRangeException, and a due job stays where it is.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "TECH-31")]
    public Task ALookAheadOfZeroOrLess_IsRefused_AndPromotesNothing() =>
        FrozenCheckAsync(ALookAheadOfZeroOrLess_IsRefused_AndPromotesNothingAsync);

    /// <summary>
    /// Cancelled, requeued, running, succeeded and deleted jobs do not count, though the times they were scheduled or
    /// retried at are still ahead.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "TECH-31")]
    public Task CancelledRequeuedFinishedAndDeletedJobs_DoNotCount_ThoughTheirTimesAreAhead() =>
        FrozenCheckAsync(s => CancelledRequeuedFinishedAndDeletedJobs_DoNotCount_ThoughTheirTimesAreAheadAsync(s.Store, s.ClockStepBack));

    /// <summary>
    /// Promotions racing on several nodes move each due job once, recorded once, and report no next due time but the one
    /// job still ahead.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-115")]
    public Task RacingPromotions_MoveEachDueJobOnce_AndEachReportsTheJobStillAhead() =>
        FrozenCheckAsync(async s => await RacingPromotions_MoveEachDueJobOnce_AndEachReportsTheJobStillAheadAsync(s, await NodesAsync(s, 4), 8, RaceRoundCount));

    // The time is frozen before the check reads Store, as FreezeTimeAsync may give a different one.
    private Task FrozenCheckAsync(Func<ConformanceStore, Task> check) =>
        StoreCheckAsync(async s =>
        {
            await s.FreezeTimeAsync(Ct);
            await check(s);
        });
}
