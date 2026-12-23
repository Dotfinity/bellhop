using Bellhop.Jobs;
using static Bellhop.Storage.Conformance.Checks.ContinuationStoreChecks;

namespace Bellhop.Storage.Conformance.Batches;

/// <summary>
/// Continuations and chains: a store keeps them awaiting, resolves each in the same write as its parent's outcome,
/// cascades cancellations down, and refuses what the contract forbids.
/// </summary>
public abstract class ContinuationConformance : StoreConformance
{
    /// <summary>Each state a parent is unfinished in, with each condition.</summary>
    public static TheoryData<JobState, ContinuationCondition> UnfinishedParents => Cross(UnfinishedParentStates, Conditions);

    /// <summary>Each state a parent is finished in, with each condition.</summary>
    public static TheoryData<JobState, ContinuationCondition> FinishedParents => Cross(FinishedParentStates, Conditions);

    /// <summary>Each outcome of a parent by name, with each condition.</summary>
    public static TheoryData<string, ContinuationCondition> Outcomes => Cross(Enum.GetNames<Outcome>(), Conditions);

    /// <summary>Each condition a continuation can wait on.</summary>
    public static TheoryData<ContinuationCondition> EachCondition => new(Conditions);

    /// <summary>Each way a parent can be missing, by name.</summary>
    public static TheoryData<string> EachMissingParent => new(Enum.GetNames<MissingParent>());

    /// <summary>A continuation of an unfinished parent is stored awaiting with its parent and condition, and nothing takes it.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-170")]
    [MemberData(nameof(UnfinishedParents), MemberType = typeof(ContinuationConformance))]
    public Task AContinuationOfAnUnfinishedParent_IsStoredAwaiting_WithItsParentAndCondition_AndNothingTakesIt(JobState parent, ContinuationCondition condition) =>
        ContinuationCheckAsync(s => AContinuationOfAnUnfinishedParent_IsStoredAwaiting_WithItsParentAndCondition_AndNothingTakesItAsync(s, parent, condition));

    /// <summary>A parent's outcome resolves its awaiting continuation in the same write, by its condition.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-134")]
    [MemberData(nameof(Outcomes), MemberType = typeof(ContinuationConformance))]
    public Task AParentsOutcome_ResolvesItsAwaitingContinuation_InTheSameWrite_ByItsCondition(string outcome, ContinuationCondition condition) =>
        ContinuationCheckAsync(s => AParentsOutcome_ResolvesItsAwaitingContinuation_InTheSameWrite_ByItsConditionAsync(s, Enum.Parse<Outcome>(outcome), condition));

    /// <summary>A failed attempt that retries, a lease taken back for another attempt, and a stale run's success resolve nothing.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [MemberData(nameof(EachCondition), MemberType = typeof(ContinuationConformance))]
    public Task AFailedAttemptThatRetries_ALeaseTakenBackForAnotherAttempt_AndAStaleRunsSuccess_ResolveNothing(ContinuationCondition condition) =>
        ContinuationCheckAsync(s => AFailedAttemptThatRetries_ALeaseTakenBackForAnotherAttempt_AndAStaleRunsSuccess_ResolveNothingAsync(s, condition));

    /// <summary>A continuation of a finished parent is resolved at once as if the parent had just finished.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-175")]
    [MemberData(nameof(FinishedParents), MemberType = typeof(ContinuationConformance))]
    public Task AContinuationOfAFinishedParent_IsResolvedAtOnce_AsIfTheParentHadJustFinished(JobState parent, ContinuationCondition condition) =>
        ContinuationCheckAsync(s => AContinuationOfAFinishedParent_IsResolvedAtOnce_AsIfTheParentHadJustFinishedAsync(s, parent, condition));

    /// <summary>An on success continuation of a dead lettered parent is resolved by what the requeued parent does.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-175")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "LIV-102")]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public Task AnOnSuccessContinuationOfADeadLetteredParent_IsResolvedByWhatTheRequeuedParentDoes(bool addedAfterTheDeadLetter, bool requeuedParentSucceeds) =>
        ContinuationCheckAsync(s => AnOnSuccessContinuationOfADeadLetteredParent_IsResolvedByWhatTheRequeuedParentDoesAsync(s, addedAfterTheDeadLetter, requeuedParentSucceeds));

    /// <summary>A cancelled step cancels every later step of a three step chain, in the same write.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-176")]
    public Task ACancelledStep_CancelsEveryLaterStepOfAThreeStepChain_InTheSameWrite() =>
        ContinuationCheckAsync(ACancelledStep_CancelsEveryLaterStepOfAThreeStepChain_InTheSameWriteAsync);

    /// <summary>A cancellation cascades down a tree, listing each continuation after the job it continues.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-173")]
    public Task ACancellation_CascadesDownATree_ListingEachContinuationAfterTheJobItContinues() =>
        ContinuationCheckAsync(ACancellation_CascadesDownATree_ListingEachContinuationAfterTheJobItContinuesAsync);

    /// <summary>An on failure continuation cancelled by its parents success records condition not met, and takes its own continuations with it.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-171")]
    public Task AnOnFailureContinuationCancelledByItsParentsSuccess_RecordsConditionNotMet_AndTakesItsOwnContinuationsWithIt() =>
        ContinuationCheckAsync(AnOnFailureContinuationCancelledByItsParentsSuccess_RecordsConditionNotMet_AndTakesItsOwnContinuationsWithItAsync);

    /// <summary>An operator's cancel of an awaiting continuation records reason Cancelled, cascades below it, and the parent's success leaves it.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-171")]
    public Task AnOperatorCancelOfAnAwaitingContinuation_RecordsReasonCancelled_CascadesBelowIt_AndTheParentsSuccessLeavesIt() =>
        ContinuationCheckAsync(AnOperatorCancelOfAnAwaitingContinuation_RecordsReasonCancelled_CascadesBelowIt_AndTheParentsSuccessLeavesItAsync);

    /// <summary>A chain stores the first step enqueued, and each later step an awaiting on success continuation of the one before.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-176")]
    public Task AChain_StoresTheFirstStepEnqueued_AndEachLaterStepAnAwaitingOnSuccessContinuationOfTheOneBefore() =>
        ContinuationCheckAsync(AChain_StoresTheFirstStepEnqueued_AndEachLaterStepAnAwaitingOnSuccessContinuationOfTheOneBeforeAsync);

    /// <summary>A chain runs step by step, and a dead lettered step that is requeued and succeeds carries it on.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-171")]
    public Task AChain_RunsStepByStep_AndADeadLetteredStepThatIsRequeuedAndSucceeds_CarriesItOn() =>
        ContinuationCheckAsync(AChain_RunsStepByStep_AndADeadLetteredStepThatIsRequeuedAndSucceeds_CarriesItOnAsync);

    /// <summary>Continuation and chain arguments that break the contract are refused, and nothing is stored.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-170")]
    [Trait("Req", "REQ-176")]
    public Task ContinuationAndChainArguments_ThatBreakTheContract_AreRefused_AndNothingIsStored() =>
        ContinuationCheckAsync(ContinuationAndChainArguments_ThatBreakTheContract_AreRefused_AndNothingIsStoredAsync);

    /// <summary>A continuation of a parent no stored job has is refused, and nothing is stored.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-138")]
    [Trait("Req", "REQ-145")]
    [MemberData(nameof(EachMissingParent), MemberType = typeof(ContinuationConformance))]
    public Task AContinuationOfAParentNoStoredJobHas_IsRefused_AndNothingIsStored(string how) =>
        ContinuationCheckAsync(s => AContinuationOfAParentNoStoredJobHas_IsRefused_AndNothingIsStoredAsync(s, Enum.Parse<MissingParent>(how)));

    /// <summary>A continuation whose key an active job holds stores nothing, and names the holder: in its answer, or under Error in the exception.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-152")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.Error)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    public Task AContinuationWhoseKeyAnActiveJobHolds_StoresNothing_AndNamesTheHolder(DuplicatePolicy policy) =>
        ContinuationCheckAsync(s => AContinuationWhoseKeyAnActiveJobHolds_StoresNothing_AndNamesTheHolderAsync(s, policy));

    /// <summary>An awaiting continuation holds its key, and one stored cancelled holds none.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-175")]
    public Task AnAwaitingContinuationHoldsItsKey_AndOneStoredCancelledHoldsNone() =>
        ContinuationCheckAsync(AnAwaitingContinuationHoldsItsKey_AndOneStoredCancelledHoldsNoneAsync);

    /// <summary>A chain step whose key is held under Error fails the call, naming the holder, and no step is stored.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "REQ-176")]
    public Task AChainStepWhoseKeyIsHeld_UnderError_FailsTheCall_NamingTheHolder_AndStoresNoStep() =>
        ContinuationCheckAsync(AChainStepWhoseKeyIsHeld_UnderError_FailsTheCall_NamingTheHolder_AndStoresNoStepAsync);

    /// <summary>A chain step whose key is held under another policy is not stored, and the next step continues the holder.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-176")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    public Task AChainStepWhoseKeyIsHeld_UnderAnotherPolicy_IsNotStored_AndTheNextStepContinuesTheHolder(DuplicatePolicy policy) =>
        ContinuationCheckAsync(s => AChainStepWhoseKeyIsHeld_UnderAnotherPolicy_IsNotStored_AndTheNextStepContinuesTheHolderAsync(s, policy));

    /// <summary>A requeued parent releases no continuation a second time.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ARequeuedParent_ReleasesNoContinuationASecondTime(bool deadLettered) =>
        ContinuationCheckAsync(s => ARequeuedParent_ReleasesNoContinuationASecondTimeAsync(s, deadLettered));

    /// <summary>A requeued cancelled parent leaves its cancelled continuations cancelled, and a cancel leaves a released one.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "REQ-173")]
    public Task ARequeuedCancelledParent_LeavesItsCancelledContinuationsCancelled_AndACancelLeavesAReleasedOne() =>
        ContinuationCheckAsync(ARequeuedCancelledParent_LeavesItsCancelledContinuationsCancelled_AndACancelLeavesAReleasedOneAsync);

    /// <summary>Deleting or removing a finished parent cancels its awaiting continuations, and leaves the others.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-188")]
    public Task DeletingOrRemovingAFinishedParent_CancelsItsAwaitingContinuations_AndLeavesTheOthers() =>
        ContinuationCheckAsync(DeletingOrRemovingAFinishedParent_CancelsItsAwaitingContinuations_AndLeavesTheOthersAsync);

    /// <summary>A deleted awaiting continuation is not resolved by its parents outcome.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-171")]
    public Task ADeletedAwaitingContinuation_IsNotResolvedByItsParentsOutcome() =>
        ContinuationCheckAsync(ADeletedAwaitingContinuation_IsNotResolvedByItsParentsOutcomeAsync);

    private static TheoryData<T1, T2> Cross<T1, T2>(IEnumerable<T1> first, IEnumerable<T2> second)
    {
        var data = new TheoryData<T1, T2>();
        foreach (var a in first)
        {
            foreach (var b in second)
            {
                data.Add(a, b);
            }
        }

        return data;
    }
}
