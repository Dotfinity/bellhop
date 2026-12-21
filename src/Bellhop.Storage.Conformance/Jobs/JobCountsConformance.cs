using Bellhop.Jobs;
using Bellhop.Storage.Conformance.Checks;
using static Bellhop.Storage.Conformance.Checks.JobCountsStoreChecks;

namespace Bellhop.Storage.Conformance.Jobs;

/// <summary>
/// The job counts the dashboard's overview reads: every state's count, and the successes and failed attempts of the window
/// before the store's time.
/// </summary>
/// <remarks>
/// Every test is virtual, so a store whose engine legitimately differs overrides one with its own expectation: see
/// <see cref="StoreConformance"/>.
/// </remarks>
public abstract class JobCountsConformance : StoreConformance
{
    /// <summary>An empty store counts every state as zero, at the store's time.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-307")]
    public virtual Task AnEmptyStore_CountsEveryStateAsZero_AtTheStoresTime() =>
        CheckAsync(AnEmptyStore_CountsEveryStateAsZero_AtTheStoresTimeAsync);

    /// <summary>Jobs in every state are each counted in their own, and the successes and failed attempts with them.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-307")]
    public virtual Task JobsInEveryState_AreEachCountedInTheirState() =>
        CheckAsync(JobsInEveryState_AreEachCountedInTheirStateAsync);

    /// <summary>The window holds the transitions later than its start; one exactly at its start is out.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-307")]
    public virtual Task TheWindow_HoldsTransitionsLaterThanItsStart_SoOneExactlyAtItsStartIsOut() =>
        CheckAsync(TheWindow_HoldsTransitionsLaterThanItsStart_SoOneExactlyAtItsStartIsOutAsync);

    /// <summary>Successes are counted by transition, so a job requeued and run again counts twice whatever state it is in now.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-307")]
    public virtual Task Succeeded_CountsTransitions_SoAJobRequeuedAndRunAgainCountsTwice_WhateverStateItIsInNow() =>
        CheckAsync(Succeeded_CountsTransitions_SoAJobRequeuedAndRunAgainCountsTwice_WhateverStateItIsInNowAsync);

    /// <summary>A failed attempt is counted whatever reason ended it.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-307")]
    [InlineData(JobTransitionReason.Failed)]
    [InlineData(JobTransitionReason.AttemptsExhausted)]
    [InlineData(JobTransitionReason.RetryDeclined)]
    [InlineData(JobTransitionReason.PermanentFailure)]
    [InlineData(JobTransitionReason.Timeout)]
    [InlineData(JobTransitionReason.InlineFailure)]
    [InlineData(JobTransitionReason.Interrupted)]
    public virtual Task FailedAttempts_CountsAnAttemptEndedFor(JobTransitionReason reason) =>
        CheckAsync(s => FailedAttempts_CountsAnAttemptEndedForAsync(s, reason));

    /// <summary>Attempts given back at shutdown, cancellations and every other transition are no failed attempts.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-307")]
    public virtual Task FailedAttempts_LeavesOutAttemptsGivenBackAtShutdown_Cancellations_AndEveryOtherTransition() =>
        CheckAsync(FailedAttempts_LeavesOutAttemptsGivenBackAtShutdown_Cancellations_AndEveryOtherTransitionAsync);

    /// <summary>A window longer than the whole history counts all of it.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-307")]
    public virtual Task AWindowLongerThanTheWholeHistory_CountsAllOfIt() =>
        CheckAsync(AWindowLongerThanTheWholeHistory_CountsAllOfItAsync);

    /// <summary>A removed job is no longer counted, nor its history.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-307")]
    public virtual Task ARemovedJob_IsNoLongerCounted_NorItsHistory() =>
        CheckAsync(ARemovedJob_IsNoLongerCounted_NorItsHistoryAsync);

    /// <summary>Counting changes no job and no history.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-307")]
    public virtual Task Counting_ChangesNothing() =>
        CheckAsync(Counting_ChangesNothingAsync);

    /// <summary>A window that is not positive is refused.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-307")]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    public virtual Task AWindowThatIsNotPositive_IsRefused(long ticks) =>
        CheckAsync(s => AWindowThatIsNotPositive_IsRefusedAsync(s, ticks));

    /// <summary>A cancelled call throws.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-307")]
    public virtual Task ACancelledCall_Throws() =>
        CheckAsync(ACancelledCall_ThrowsAsync);

    // The time is frozen before the check reads Store, as FreezeTimeAsync may give a different one.
    private Task CheckAsync(Func<QueryStore, Task> check) =>
        StoreCheckAsync(async s =>
        {
            await s.FreezeTimeAsync(Ct);
            await check(new QueryStore(s));
        });
}
