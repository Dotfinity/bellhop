using Bellhop.Jobs;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.ContinuationStoreChecks;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps continuations and chains, and resolves a continuation in the same write as its parent's
/// outcome. The checks are shared with the PostgreSQL store's tests, see <see cref="ContinuationStoreChecks"/>; the
/// cases after them use what only the in-memory store offers.
/// </summary>
public sealed class ContinuationStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState, ContinuationCondition> UnfinishedParents =>
        Cross(UnfinishedParentStates, Conditions);

    public static TheoryData<JobState, ContinuationCondition> FinishedParents =>
        Cross(FinishedParentStates, Conditions);

    // By name: the checks' enums are internal, so a public test method cannot take them.
    public static TheoryData<string, ContinuationCondition> Outcomes =>
        Cross(Enum.GetNames<Outcome>(), Conditions);

    public static TheoryData<ContinuationCondition> EachCondition => new(Conditions);

    public static TheoryData<string> EachMissingParent => new(Enum.GetNames<MissingParent>());

    [Theory]
    [Trait("Req", "REQ-170")]
    [MemberData(nameof(UnfinishedParents))]
    public Task AContinuationOfAnUnfinishedParent_IsStoredAwaiting_WithItsParentAndCondition_AndNothingTakesIt(JobState parent, ContinuationCondition condition) =>
        AContinuationOfAnUnfinishedParent_IsStoredAwaiting_WithItsParentAndCondition_AndNothingTakesItAsync(new MemoryContinuationStore(), parent, condition);

    [Theory]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-134")]
    [MemberData(nameof(Outcomes))]
    public Task AParentsOutcome_ResolvesItsAwaitingContinuation_InTheSameWrite_ByItsCondition(string outcome, ContinuationCondition condition) =>
        AParentsOutcome_ResolvesItsAwaitingContinuation_InTheSameWrite_ByItsConditionAsync(
            new MemoryContinuationStore(), Enum.Parse<Outcome>(outcome), condition);

    [Theory]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [MemberData(nameof(EachCondition))]
    public Task AFailedAttemptThatRetries_ALeaseTakenBackForAnotherAttempt_AndAStaleRunsSuccess_ResolveNothing(ContinuationCondition condition) =>
        AFailedAttemptThatRetries_ALeaseTakenBackForAnotherAttempt_AndAStaleRunsSuccess_ResolveNothingAsync(new MemoryContinuationStore(), condition);

    [Theory]
    [Trait("Req", "REQ-175")]
    [MemberData(nameof(FinishedParents))]
    public Task AContinuationOfAFinishedParent_IsResolvedAtOnce_AsIfTheParentHadJustFinished(JobState parent, ContinuationCondition condition) =>
        AContinuationOfAFinishedParent_IsResolvedAtOnce_AsIfTheParentHadJustFinishedAsync(new MemoryContinuationStore(), parent, condition);

    [Theory]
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
        AnOnSuccessContinuationOfADeadLetteredParent_IsResolvedByWhatTheRequeuedParentDoesAsync(
            new MemoryContinuationStore(), addedAfterTheDeadLetter, requeuedParentSucceeds);

    [Fact]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-176")]
    public Task ACancelledStep_CancelsEveryLaterStepOfAThreeStepChain_InTheSameWrite() =>
        ACancelledStep_CancelsEveryLaterStepOfAThreeStepChain_InTheSameWriteAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-173")]
    public Task ACancellation_CascadesDownATree_ListingEachContinuationAfterTheJobItContinues() =>
        ACancellation_CascadesDownATree_ListingEachContinuationAfterTheJobItContinuesAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-171")]
    public Task AnOnFailureContinuationCancelledByItsParentsSuccess_RecordsConditionNotMet_AndTakesItsOwnContinuationsWithIt() =>
        AnOnFailureContinuationCancelledByItsParentsSuccess_RecordsConditionNotMet_AndTakesItsOwnContinuationsWithItAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-171")]
    public Task AnOperatorCancelOfAnAwaitingContinuation_RecordsReasonCancelled_CascadesBelowIt_AndTheParentsSuccessLeavesIt() =>
        AnOperatorCancelOfAnAwaitingContinuation_RecordsReasonCancelled_CascadesBelowIt_AndTheParentsSuccessLeavesItAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-176")]
    public Task AChain_StoresTheFirstStepEnqueued_AndEachLaterStepAnAwaitingOnSuccessContinuationOfTheOneBefore() =>
        AChain_StoresTheFirstStepEnqueued_AndEachLaterStepAnAwaitingOnSuccessContinuationOfTheOneBeforeAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-171")]
    public Task AChain_RunsStepByStep_AndADeadLetteredStepThatIsRequeuedAndSucceeds_CarriesItOn() =>
        AChain_RunsStepByStep_AndADeadLetteredStepThatIsRequeuedAndSucceeds_CarriesItOnAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-170")]
    [Trait("Req", "REQ-176")]
    public Task ContinuationAndChainArguments_ThatBreakTheContract_AreRefused_AndNothingIsStored() =>
        ContinuationAndChainArguments_ThatBreakTheContract_AreRefused_AndNothingIsStoredAsync(new MemoryContinuationStore());

    [Theory]
    [Trait("Req", "INV-138")]
    [Trait("Req", "REQ-145")]
    [MemberData(nameof(EachMissingParent))]
    public Task AContinuationOfAParentNoStoredJobHas_IsRefused_AndNothingIsStored(string how) =>
        AContinuationOfAParentNoStoredJobHas_IsRefused_AndNothingIsStoredAsync(new MemoryContinuationStore(), Enum.Parse<MissingParent>(how));

    [Theory]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-152")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.Error)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    public Task AContinuationWhoseKeyAnActiveJobHolds_StoresNothing_AndReturnsTheHolder_WhateverThePolicy(DuplicatePolicy policy) =>
        AContinuationWhoseKeyAnActiveJobHolds_StoresNothing_AndReturnsTheHolder_WhateverThePolicyAsync(new MemoryContinuationStore(), policy);

    [Fact]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-175")]
    public Task AnAwaitingContinuationHoldsItsKey_AndOneStoredCancelledHoldsNone() =>
        AnAwaitingContinuationHoldsItsKey_AndOneStoredCancelledHoldsNoneAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "REQ-176")]
    public Task AChainStepWhoseKeyIsHeld_UnderError_StoresNoStep_AndTheAnswerEndsAtThatStep() =>
        AChainStepWhoseKeyIsHeld_UnderError_StoresNoStep_AndTheAnswerEndsAtThatStepAsync(new MemoryContinuationStore());

    [Theory]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-176")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    public Task AChainStepWhoseKeyIsHeld_UnderAnotherPolicy_IsNotStored_AndTheNextStepContinuesTheHolder(DuplicatePolicy policy) =>
        AChainStepWhoseKeyIsHeld_UnderAnotherPolicy_IsNotStored_AndTheNextStepContinuesTheHolderAsync(new MemoryContinuationStore(), policy);

    [Theory]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ARequeuedParent_ReleasesNoContinuationASecondTime(bool deadLettered) =>
        ARequeuedParent_ReleasesNoContinuationASecondTimeAsync(new MemoryContinuationStore(), deadLettered);

    [Fact]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "REQ-173")]
    public Task ARequeuedCancelledParent_LeavesItsCancelledContinuationsCancelled_AndACancelLeavesAReleasedOne() =>
        ARequeuedCancelledParent_LeavesItsCancelledContinuationsCancelled_AndACancelLeavesAReleasedOneAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-144")]
    public Task DeletingOrRemovingAFinishedParent_CancelsItsAwaitingContinuations_AndLeavesTheOthers() =>
        DeletingOrRemovingAFinishedParent_CancelsItsAwaitingContinuations_AndLeavesTheOthersAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-171")]
    public Task ADeletedAwaitingContinuation_IsNotResolvedByItsParentsOutcome() =>
        ADeletedAwaitingContinuation_IsNotResolvedByItsParentsOutcomeAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-176")]
    public async Task ACancelledFirstStepOfALongChain_CancelsEveryStepBelowIt_InChainOrder()
    {
        const int length = 5_000;
        var s = new MemoryContinuationStore();
        var steps = await s.Store.CreateChainAsync([.. Enumerable.Range(0, length).Select(_ => ContinuationStore.Child())], "client", Ct);

        var cancellation = await s.Store.CancelJobAsync(steps[0].JobId, "operator", Ct);

        cancellation!.Continuations.Jobs.Select(j => j.Id).Should().Equal(steps.Skip(1).Select(c => c.JobId), "no step is left awaiting, and each follows the one it continues");
        s.Memory.ListJobs().Should().AllSatisfy(j => j.State.Should().Be(JobState.Cancelled));
    }

    [Fact]
    [Trait("Req", "REQ-171")]
    public async Task AContinuationInsertedForATest_IsResolvedByItsParentsOutcome_AsOneTheStoreCreated()
    {
        var s = new MemoryContinuationStore();
        var (parent, claim) = await s.ProcessingAsync();
        var inserted = s.Memory.InsertForTest(ContinuationStore.Child(parent), JobState.Awaiting, condition: ContinuationCondition.OnCompletion);

        var resolved = await s.Store.MarkJobSucceededAsync(parent, claim.LeaseToken, "runner", null, Ct);

        resolved!.Jobs.Select(j => (j.Id, j.State)).Should().Equal((inserted, JobState.Enqueued));
        s.Memory.Job(inserted).ContinuationCondition.Should().Be(ContinuationCondition.OnCompletion);
        FluentActions.Invoking(() => s.Memory.InsertForTest(ContinuationStore.Child(), JobState.Awaiting, condition: ContinuationCondition.OnSuccess))
            .Should().Throw<ArgumentException>("a continuation needs its parent's id");
    }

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
