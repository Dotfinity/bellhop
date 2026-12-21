using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using static Bellhop.Storage.Conformance.Checks.StoppedOccurrenceStoreChecks;

namespace Bellhop.Storage.Conformance.Recurring;

/// <summary>
/// The waiting occurrences of a recurring job that is paused, orphaned or removed: skipped in the same write that stops the
/// job and in no other, skipped instead of started once the name is no longer stored, and never both started and skipped
/// when those writes race a waiting start or a trigger now on another node.
/// </summary>
/// <remarks>
/// The checks need a store that keeps occurrences. Every test is virtual, so a store whose engine legitimately differs overrides one with its own expectation: see
/// <see cref="StoreConformance"/>.
/// </remarks>
public abstract class StoppedOccurrenceConformance : StoreConformance
{
    /// <summary>A pause skips both waiting occurrences, and neither starts after the resume.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-215")]
    public virtual Task APause_SkipsBothWaitingOccurrencesOfAQueue2Job_AndNeitherStartsAfterTheResume() =>
        CheckAsync(APause_SkipsBothWaitingOccurrencesOfAQueue2Job_AndNeitherStartsAfterTheResumeAsync);

    /// <summary>
    /// A pause, an orphaning and a removal, from each state they are made in, skip every waiting occurrence with their
    /// reason and record the skip as the last outcome.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-207")]
    [Trait("Req", "REQ-213")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-231")]
    [Trait("Req", "TECH-45")]
    [InlineData("pause", RecurringJobState.Active, RecurringOccurrenceSkipReason.Paused)]
    [InlineData("orphaning", RecurringJobState.Active, RecurringOccurrenceSkipReason.Orphaned)]
    [InlineData("orphaning", RecurringJobState.Paused, RecurringOccurrenceSkipReason.Orphaned)]
    [InlineData("removal", RecurringJobState.Active, RecurringOccurrenceSkipReason.Removed)]
    [InlineData("removal", RecurringJobState.Paused, RecurringOccurrenceSkipReason.Removed)]
    [InlineData("removal", RecurringJobState.Orphaned, RecurringOccurrenceSkipReason.Removed)]
    public virtual Task AWriteThatStopsTheJob_SkipsEachWaitingOccurrence_WithItsReason_AndRecordsTheSkipAsTheLastOutcome(string write, RecurringJobState from, RecurringOccurrenceSkipReason reason) =>
        CheckAsync(s => AWriteThatStopsTheJob_SkipsEachWaitingOccurrence_WithItsReason_AndRecordsTheSkipAsTheLastOutcomeAsync(s, write, from, reason));

    /// <summary>A resume, a restore and an edit skip nothing, so the waiting occurrence starts in its turn.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-237")]
    [InlineData("resume", RecurringJobState.Paused)]
    [InlineData("restore", RecurringJobState.Orphaned)]
    [InlineData("edit", RecurringJobState.Active)]
    [InlineData("edit", RecurringJobState.Paused)]
    [InlineData("edit", RecurringJobState.Orphaned)]
    public virtual Task AWriteThatDoesNotStopTheJob_SkipsNothing_SoTheWaitingOccurrenceStillStartsInItsTurn(string write, RecurringJobState from) =>
        CheckAsync(s => AWriteThatDoesNotStopTheJob_SkipsNothing_SoTheWaitingOccurrenceStillStartsInItsTurnAsync(s, write, from));

    /// <summary>A stop write from a stale read skips nothing and changes nothing.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "TECH-45")]
    [InlineData("pause")]
    [InlineData("orphaning")]
    [InlineData("removal")]
    public virtual Task AStopWriteThatLosesItsCompareAndSet_SkipsNothing_AndChangesNothing(string write) =>
        CheckAsync(s => AStopWriteThatLosesItsCompareAndSet_SkipsNothing_AndChangesNothingAsync(s, write));

    /// <summary>A stop write leaves the occurrences of other recurring jobs alone.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-237")]
    public virtual Task AStopWrite_LeavesTheOccurrencesOfOtherRecurringJobsAlone() =>
        CheckAsync(AStopWrite_LeavesTheOccurrencesOfOtherRecurringJobsAloneAsync);

    /// <summary>An occurrence that starts to wait after the pause or orphaning is not skipped by it, and starts in its turn.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-226")]
    [InlineData(RecurringJobState.Paused)]
    [InlineData(RecurringJobState.Orphaned)]
    public virtual Task AnOccurrenceThatWaitsAfterThePauseOrOrphaning_IsNotSkipped_AndStartsInItsTurn(RecurringJobState state) =>
        CheckAsync(s => AnOccurrenceThatWaitsAfterThePauseOrOrphaning_IsNotSkipped_AndStartsInItsTurnAsync(s, state));

    /// <summary>
    /// A waiting occurrence of a name no longer stored is skipped as removed by the next waiting start, though its earlier
    /// job is unfinished.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-231")]
    public virtual Task AWaitingOccurrenceOfANameNoLongerStored_IsSkippedAsRemovedByTheNextWaitingStart_EvenWithItsEarlierJobUnfinished() =>
        CheckAsync(AWaitingOccurrenceOfANameNoLongerStored_IsSkippedAsRemovedByTheNextWaitingStart_EvenWithItsEarlierJobUnfinishedAsync);

    /// <summary>Adding the name again skips as removed what a late trigger left waiting, so it never starts for the new job.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-231")]
    public virtual Task AddingTheNameAgain_SkipsAsRemovedWhatALateTriggerLeftWaiting_SoItNeverStartsForTheNewJob() =>
        CheckAsync(AddingTheNameAgain_SkipsAsRemovedWhatALateTriggerLeftWaiting_SoItNeverStartsForTheNewJobAsync);

    /// <summary>An add that finds the name taken skips nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-237")]
    public virtual Task AnAddThatFindsTheNameTaken_SkipsNothing() =>
        CheckAsync(AnAddThatFindsTheNameTaken_SkipsNothingAsync);

    /// <summary>A waiting start that skips as removed stops at its maximum, and the next call skips the rest.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-237")]
    public virtual Task AWaitingStartThatSkipsAsRemoved_StopsAtItsMaximum_AndTheNextCallSkipsTheRest() =>
        CheckAsync(AWaitingStartThatSkipsAsRemoved_StopsAtItsMaximum_AndTheNextCallSkipsTheRestAsync);

    /// <summary>
    /// A pause racing the start of a waiting occurrence on another node ends it started with one job, or skipped as paused
    /// with none, round after round.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "TECH-31")]
    public virtual Task APauseRacingTheStartOfAWaitingOccurrence_EndsItStartedWithOneJob_OrSkippedAsPausedWithNone() =>
        StoreCheckAsync(async s =>
            await APauseRacingTheStartOfAWaitingOccurrence_EndsItStartedWithOneJob_OrSkippedAsPausedWithNoneAsync(
                new RecurringStore(s), await NodesAsync(s, 2), RaceRoundCount));

    /// <summary>
    /// A removal or an orphaning racing a trigger now on another node never leaves the occurrence to start for a job that is
    /// gone, round after round.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-226")]
    [Trait("Req", "TECH-31")]
    [InlineData("removal", RecurringOccurrenceSkipReason.Removed)]
    [InlineData("orphaning", RecurringOccurrenceSkipReason.Orphaned)]
    public virtual Task ARemovalOrOrphaningRacingATriggerNow_NeverLeavesItsOccurrenceToStartForAJobThatIsGone(string write, RecurringOccurrenceSkipReason reason) =>
        StoreCheckAsync(async s =>
            await ARemovalOrOrphaningRacingATriggerNow_NeverLeavesItsOccurrenceToStartForAJobThatIsGoneAsync(
                new RecurringStore(s), await NodesAsync(s, 2), write, reason, RaceRoundCount));

    // The time is frozen before the check reads Store, as FreezeTimeAsync may give a different one.
    private Task CheckAsync(Func<RecurringStore, Task> check) =>
        StoreCheckAsync(async s =>
        {
            await s.FreezeTimeAsync(Ct);
            await check(new RecurringStore(s));
        });
}
