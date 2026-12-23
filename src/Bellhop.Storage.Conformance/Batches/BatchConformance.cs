using Bellhop.Jobs;
using static Bellhop.Storage.Conformance.Checks.BatchStoreChecks;

namespace Bellhop.Storage.Conformance.Batches;

/// <summary>
/// Batches: a store keeps one whole, moves it in the same write as its last member's outcome or removal, releases its
/// continuations once, cancels what would await something removed, and removes a finished batch with its members once
/// each is past its retention.
/// </summary>
public abstract class BatchConformance : StoreConformance
{
    /// <summary>The ways the last member of a batch ends, by name.</summary>
    public static TheoryData<string> LastMemberEnds => new(LastEnds.Select(end => end.ToString()));

    /// <summary>Every way a member ends, by name.</summary>
    public static TheoryData<string> EveryMemberEnd => new(Enum.GetNames<MemberEnd>());

    /// <summary>The states a member is still unfinished in.</summary>
    public static TheoryData<JobState> UnfinishedStates => new(UnfinishedMemberStates);

    /// <summary>The states a member is finished in.</summary>
    public static TheoryData<JobState> FinishedStates => new(JobState.Succeeded, JobState.Cancelled, JobState.DeadLettered);

    /// <summary>A batch is stored open, its members enqueued with its id, and its continuations awaiting with its id and no parent.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-177")]
    public Task ABatch_IsStoredOpen_ItsMembersEnqueuedWithItsId_AndItsContinuationsAwaitingWithItsIdAndNoParent() =>
        ContinuationCheckAsync(ABatch_IsStoredOpen_ItsMembersEnqueuedWithItsId_AndItsContinuationsAwaitingWithItsIdAndNoParentAsync);

    /// <summary>Batch arguments that break the contract are refused, and nothing is stored.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-177")]
    public Task BatchArguments_ThatBreakTheContract_AreRefused_AndNothingIsStored() =>
        ContinuationCheckAsync(BatchArguments_ThatBreakTheContract_AreRefused_AndNothingIsStoredAsync);

    /// <summary>An entry whose key is held under Error fails the call, naming the holder, and nothing of the batch is stored.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-152")]
    [InlineData("an active job")]
    [InlineData("an earlier member")]
    [InlineData("an active job, from a continuation")]
    public Task AnEntryWhoseKeyIsHeld_UnderError_FailsTheCall_NamingTheHolder_AndStoresNothingOfTheBatch(string heldBy) =>
        ContinuationCheckAsync(s => AnEntryWhoseKeyIsHeld_UnderError_FailsTheCall_NamingTheHolder_AndStoresNothingOfTheBatchAsync(s, heldBy));

    /// <summary>A member whose key is held under another policy is not created, and is no member, so the batch waits only for the others.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-179")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    public Task AMemberWhoseKeyIsHeld_UnderAnotherPolicy_IsNotCreated_AndIsNoMember_SoTheBatchWaitsOnlyForTheOthers(DuplicatePolicy policy) =>
        ContinuationCheckAsync(s => AMemberWhoseKeyIsHeld_UnderAnotherPolicy_IsNotCreated_AndIsNoMember_SoTheBatchWaitsOnlyForTheOthersAsync(s, policy));

    /// <summary>A batch none of whose members is created is stored succeeded, and its continuations enqueued at once.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    public Task ABatchNoneOfWhoseMembersIsCreated_IsStoredSucceeded_AndItsContinuationsEnqueuedAtOnce() =>
        ContinuationCheckAsync(ABatchNoneOfWhoseMembersIsCreated_IsStoredSucceeded_AndItsContinuationsEnqueuedAtOnceAsync);

    /// <summary>The last member to finish moves the batch, and releases its continuations, in the same write.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [MemberData(nameof(LastMemberEnds), MemberType = typeof(BatchConformance))]
    public Task TheLastMemberToFinish_MovesTheBatch_AndReleasesItsContinuations_InTheSameWrite(string end) =>
        ContinuationCheckAsync(s => TheLastMemberToFinish_MovesTheBatch_AndReleasesItsContinuations_InTheSameWriteAsync(s, Enum.Parse<MemberEnd>(end)));

    /// <summary>A member that ends without succeeding leaves the batch open, until the others succeed, then completed.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [MemberData(nameof(EveryMemberEnd), MemberType = typeof(BatchConformance))]
    public Task AMemberThatEndsWithoutSucceeding_LeavesTheBatchOpen_UntilTheOthersSucceed_ThenCompleted(string end) =>
        ContinuationCheckAsync(s => AMemberThatEndsWithoutSucceeding_LeavesTheBatchOpen_UntilTheOthersSucceed_ThenCompletedAsync(s, Enum.Parse<MemberEnd>(end)));

    /// <summary>An unfinished member keeps the batch open, and its continuations awaiting, whatever the others did.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [MemberData(nameof(UnfinishedStates), MemberType = typeof(BatchConformance))]
    public Task AnUnfinishedMember_KeepsTheBatchOpen_AndItsContinuationsAwaiting_WhateverTheOthersDid(JobState unfinished) =>
        ContinuationCheckAsync(s => AnUnfinishedMember_KeepsTheBatchOpen_AndItsContinuationsAwaiting_WhateverTheOthersDidAsync(s, unfinished));

    /// <summary>A completed batch is upgraded to succeeded, once its requeued member succeeds, releasing only what still awaits.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "REQ-141")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ACompletedBatch_IsUpgradedToSucceeded_OnceItsRequeuedMemberSucceeds_ReleasingOnlyWhatStillAwaits(bool cancelled) =>
        ContinuationCheckAsync(s => ACompletedBatch_IsUpgradedToSucceeded_OnceItsRequeuedMemberSucceeds_ReleasingOnlyWhatStillAwaitsAsync(s, cancelled));

    /// <summary>A completed batch with a deleted member is never upgraded, and one whose requeued member ends again without success stays completed.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ACompletedBatch_WithADeletedMember_IsNeverUpgraded_AndOneWhoseRequeuedMemberEndsAgainWithoutSuccess_StaysCompleted(bool deleted) =>
        ContinuationCheckAsync(s => ACompletedBatch_WithADeletedMember_IsNeverUpgraded_AndOneWhoseRequeuedMemberEndsAgainWithoutSuccess_StaysCompletedAsync(s, deleted));

    /// <summary>A succeeded batch is final, so requeues, failures and deletes of its members move and release nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "REQ-143")]
    public Task ASucceededBatch_IsFinal_SoRequeuesFailuresAndDeletesOfItsMembersMoveAndReleaseNothing() =>
        ContinuationCheckAsync(ASucceededBatch_IsFinal_SoRequeuesFailuresAndDeletesOfItsMembersMoveAndReleaseNothingAsync);

    /// <summary>A batch continuation an operator cancelled stays cancelled, when its batch succeeds or completes.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "REQ-134")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ABatchContinuationAnOperatorCancelled_StaysCancelled_WhenItsBatchSucceedsOrCompletes(bool batchSucceeds) =>
        ContinuationCheckAsync(s => ABatchContinuationAnOperatorCancelled_StaysCancelled_WhenItsBatchSucceedsOrCompletesAsync(s, batchSucceeds));

    /// <summary>Deleting a parent cancels its awaiting continuations and every one below, and leaves the ones that no longer await.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-173")]
    [InlineData(JobState.Enqueued)]
    [InlineData(JobState.DeadLettered)]
    public Task DeletingAParent_CancelsItsAwaitingContinuationsAndEveryOneBelow_AndLeavesTheOnesThatNoLongerAwait(JobState parentState) =>
        ContinuationCheckAsync(s => DeletingAParent_CancelsItsAwaitingContinuationsAndEveryOneBelow_AndLeavesTheOnesThatNoLongerAwaitAsync(s, parentState));

    /// <summary>Deleting an awaiting continuation cancels its own continuations, and its parents outcome then resolves nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-144")]
    public Task DeletingAnAwaitingContinuation_CancelsItsOwnContinuations_AndItsParentsOutcomeThenResolvesNothing() =>
        ContinuationCheckAsync(DeletingAnAwaitingContinuation_CancelsItsOwnContinuations_AndItsParentsOutcomeThenResolvesNothingAsync);

    /// <summary>Removing a dead lettered parent by retention cancels its awaiting continuations and those below, in the same step.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-145")]
    public Task RemovingADeadLetteredParentByRetention_CancelsItsAwaitingContinuationsAndThoseBelow_InTheSameStep() =>
        ContinuationCheckAsync(RemovingADeadLetteredParentByRetention_CancelsItsAwaitingContinuationsAndThoseBelow_InTheSameStepAsync);

    /// <summary>Deleting a member cancels its own continuations, and moves its batch, in the same step.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    public Task DeletingAMember_CancelsItsOwnContinuations_AndMovesItsBatch_InTheSameStep() =>
        ContinuationCheckAsync(DeletingAMember_CancelsItsOwnContinuations_AndMovesItsBatch_InTheSameStepAsync);

    /// <summary>Retention of jobs keeps the members of an open or completed batch, and removes those of a succeeded one one by one.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-145")]
    [InlineData(BatchState.Open)]
    [InlineData(BatchState.Completed)]
    [InlineData(BatchState.Succeeded)]
    public Task RetentionOfJobs_KeepsTheMembersOfAnOpenOrCompletedBatch_AndRemovesThoseOfASucceededOneOneByOne(BatchState state) =>
        ContinuationCheckAsync(s => RetentionOfJobs_KeepsTheMembersOfAnOpenOrCompletedBatch_AndRemovesThoseOfASucceededOneOneByOneAsync(s, state));

    /// <summary>A finished batch is removed with its members and all they hold, once each is past its states retention, cancelling what awaits.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-104")]
    [InlineData(BatchState.Completed)]
    [InlineData(BatchState.Succeeded)]
    public Task AFinishedBatch_IsRemovedWithItsMembersAndAllTheyHold_OnceEachIsPastItsStatesRetention_CancellingWhatAwaits(BatchState state) =>
        ContinuationCheckAsync(s => AFinishedBatch_IsRemovedWithItsMembersAndAllTheyHold_OnceEachIsPastItsStatesRetention_CancellingWhatAwaitsAsync(s, state));

    /// <summary>A succeeded batch whose members retention removed one by one is removed with no member left.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-145")]
    public Task ASucceededBatchWhoseMembersRetentionRemovedOneByOne_IsRemovedWithNoMemberLeft() =>
        ContinuationCheckAsync(ASucceededBatchWhoseMembersRetentionRemovedOneByOne_IsRemovedWithNoMemberLeftAsync);

    /// <summary>A member not yet past its states retention holds the whole batch back, until it is.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-104")]
    [MemberData(nameof(FinishedStates), MemberType = typeof(BatchConformance))]
    public Task AMemberNotYetPastItsStatesRetention_HoldsTheWholeBatchBack_UntilItIs(JobState lastState) =>
        ContinuationCheckAsync(s => AMemberNotYetPastItsStatesRetention_HoldsTheWholeBatchBack_UntilItIsAsync(s, lastState));

    /// <summary>A requeued member holds its batch back while unfinished, and postpones the removal to its new finish.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-188")]
    public Task ARequeuedMember_HoldsItsBatchBackWhileUnfinished_AndPostponesTheRemovalToItsNewFinish() =>
        ContinuationCheckAsync(ARequeuedMember_HoldsItsBatchBackWhileUnfinished_AndPostponesTheRemovalToItsNewFinishAsync);

    /// <summary>A deleted member is skipped, and does not hold its batch back.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-192")]
    public Task ADeletedMember_IsSkipped_AndDoesNotHoldItsBatchBack() =>
        ContinuationCheckAsync(ADeletedMember_IsSkipped_AndDoesNotHoldItsBatchBackAsync);

    /// <summary>A call removes whole batches lowest id first, while its members stay within max count, but always one.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-192")]
    public Task ACall_RemovesWholeBatchesLowestIdFirst_WhileItsMembersStayWithinMaxCount_ButAlwaysOne() =>
        ContinuationCheckAsync(ACall_RemovesWholeBatchesLowestIdFirst_WhileItsMembersStayWithinMaxCount_ButAlwaysOneAsync);

    /// <summary>RemoveExpiredBatches refuses arguments that break the contract, and an unknown batch reads as null.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-192")]
    public Task RemoveExpiredBatches_RefusesArgumentsThatBreakTheContract_AndAnUnknownBatchReadsAsNull() =>
        ContinuationCheckAsync(RemoveExpiredBatches_RefusesArgumentsThatBreakTheContract_AndAnUnknownBatchReadsAsNullAsync);
}
