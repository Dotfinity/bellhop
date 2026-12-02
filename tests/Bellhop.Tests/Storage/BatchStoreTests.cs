using Bellhop.Jobs;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.BatchStoreChecks;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps batches: it stores one whole, moves it in the same write as its last member's outcome or
/// removal, releases its continuations once, cancels what would await something removed, and removes a finished batch
/// with its members once each is past its retention. The checks are shared with the PostgreSQL store's tests, see
/// <see cref="BatchStoreChecks"/>; the cases after them use what only the in-memory store offers.
/// </summary>
public sealed class BatchStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // By name: the checks' enum is internal, so a public test method cannot take it.
    public static TheoryData<string> LastMemberEnds => new(LastEnds.Select(end => end.ToString()));

    public static TheoryData<string> EveryMemberEnd => new(Enum.GetNames<MemberEnd>());

    public static TheoryData<JobState> UnfinishedStates => new(UnfinishedMemberStates);

    public static TheoryData<JobState> FinishedStates => new(JobState.Succeeded, JobState.Cancelled, JobState.DeadLettered);

    [Fact]
    [Trait("Req", "REQ-177")]
    public Task ABatch_IsStoredOpen_ItsMembersEnqueuedWithItsId_AndItsContinuationsAwaitingWithItsIdAndNoParent() =>
        ABatch_IsStoredOpen_ItsMembersEnqueuedWithItsId_AndItsContinuationsAwaitingWithItsIdAndNoParentAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-177")]
    public Task BatchArguments_ThatBreakTheContract_AreRefused_AndNothingIsStored() =>
        BatchArguments_ThatBreakTheContract_AreRefused_AndNothingIsStoredAsync(new MemoryContinuationStore());

    [Theory]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-152")]
    [InlineData("an active job")]
    [InlineData("an earlier member")]
    [InlineData("an active job, from a continuation")]
    public Task AnEntryWhoseKeyIsHeld_UnderError_StoresNothingOfTheBatch_AndTheAnswerEndsAtThatEntry(string heldBy) =>
        AnEntryWhoseKeyIsHeld_UnderError_StoresNothingOfTheBatch_AndTheAnswerEndsAtThatEntryAsync(new MemoryContinuationStore(), heldBy);

    [Theory]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-179")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    public Task AMemberWhoseKeyIsHeld_UnderAnotherPolicy_IsNotCreated_AndIsNoMember_SoTheBatchWaitsOnlyForTheOthers(DuplicatePolicy policy) =>
        AMemberWhoseKeyIsHeld_UnderAnotherPolicy_IsNotCreated_AndIsNoMember_SoTheBatchWaitsOnlyForTheOthersAsync(new MemoryContinuationStore(), policy);

    [Fact]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    public Task ABatchNoneOfWhoseMembersIsCreated_IsStoredSucceeded_AndItsContinuationsEnqueuedAtOnce() =>
        ABatchNoneOfWhoseMembersIsCreated_IsStoredSucceeded_AndItsContinuationsEnqueuedAtOnceAsync(new MemoryContinuationStore());

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [MemberData(nameof(LastMemberEnds))]
    public Task TheLastMemberToFinish_MovesTheBatch_AndReleasesItsContinuations_InTheSameWrite(string end) =>
        TheLastMemberToFinish_MovesTheBatch_AndReleasesItsContinuations_InTheSameWriteAsync(new MemoryContinuationStore(), Enum.Parse<MemberEnd>(end));

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [MemberData(nameof(EveryMemberEnd))]
    public Task AMemberThatEndsWithoutSucceeding_LeavesTheBatchOpen_UntilTheOthersSucceed_ThenCompleted(string end) =>
        AMemberThatEndsWithoutSucceeding_LeavesTheBatchOpen_UntilTheOthersSucceed_ThenCompletedAsync(new MemoryContinuationStore(), Enum.Parse<MemberEnd>(end));

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [MemberData(nameof(UnfinishedStates))]
    public Task AnUnfinishedMember_KeepsTheBatchOpen_AndItsContinuationsAwaiting_WhateverTheOthersDid(JobState unfinished) =>
        AnUnfinishedMember_KeepsTheBatchOpen_AndItsContinuationsAwaiting_WhateverTheOthersDidAsync(new MemoryContinuationStore(), unfinished);

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "REQ-141")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ACompletedBatch_IsUpgradedToSucceeded_OnceItsRequeuedMemberSucceeds_ReleasingOnlyWhatStillAwaits(bool cancelled) =>
        ACompletedBatch_IsUpgradedToSucceeded_OnceItsRequeuedMemberSucceeds_ReleasingOnlyWhatStillAwaitsAsync(new MemoryContinuationStore(), cancelled);

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ACompletedBatch_WithADeletedMember_IsNeverUpgraded_AndOneWhoseRequeuedMemberEndsAgainWithoutSuccess_StaysCompleted(bool deleted) =>
        ACompletedBatch_WithADeletedMember_IsNeverUpgraded_AndOneWhoseRequeuedMemberEndsAgainWithoutSuccess_StaysCompletedAsync(
            new MemoryContinuationStore(), deleted);

    [Fact]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "REQ-143")]
    public Task ASucceededBatch_IsFinal_SoRequeuesFailuresAndDeletesOfItsMembersMoveAndReleaseNothing() =>
        ASucceededBatch_IsFinal_SoRequeuesFailuresAndDeletesOfItsMembersMoveAndReleaseNothingAsync(new MemoryContinuationStore());

    [Theory]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "REQ-134")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ABatchContinuationAnOperatorCancelled_StaysCancelled_WhenItsBatchSucceedsOrCompletes(bool batchSucceeds) =>
        ABatchContinuationAnOperatorCancelled_StaysCancelled_WhenItsBatchSucceedsOrCompletesAsync(new MemoryContinuationStore(), batchSucceeds);

    [Theory]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-173")]
    [InlineData(JobState.Enqueued)]
    [InlineData(JobState.DeadLettered)]
    public Task DeletingAParent_CancelsItsAwaitingContinuationsAndEveryOneBelow_AndLeavesTheOnesThatNoLongerAwait(JobState parentState) =>
        DeletingAParent_CancelsItsAwaitingContinuationsAndEveryOneBelow_AndLeavesTheOnesThatNoLongerAwaitAsync(new MemoryContinuationStore(), parentState);

    [Fact]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-144")]
    public Task DeletingAnAwaitingContinuation_CancelsItsOwnContinuations_AndItsParentsOutcomeThenResolvesNothing() =>
        DeletingAnAwaitingContinuation_CancelsItsOwnContinuations_AndItsParentsOutcomeThenResolvesNothingAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-145")]
    public Task RemovingADeadLetteredParentByRetention_CancelsItsAwaitingContinuationsAndThoseBelow_InTheSameStep() =>
        RemovingADeadLetteredParentByRetention_CancelsItsAwaitingContinuationsAndThoseBelow_InTheSameStepAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    public Task DeletingAMember_CancelsItsOwnContinuations_AndMovesItsBatch_InTheSameStep() =>
        DeletingAMember_CancelsItsOwnContinuations_AndMovesItsBatch_InTheSameStepAsync(new MemoryContinuationStore());

    [Theory]
    [Trait("Req", "REQ-145")]
    [InlineData(BatchState.Open)]
    [InlineData(BatchState.Completed)]
    [InlineData(BatchState.Succeeded)]
    public Task RetentionOfJobs_KeepsTheMembersOfAnOpenOrCompletedBatch_AndRemovesThoseOfASucceededOneOneByOne(BatchState state) =>
        RetentionOfJobs_KeepsTheMembersOfAnOpenOrCompletedBatch_AndRemovesThoseOfASucceededOneOneByOneAsync(new MemoryContinuationStore(), state);

    [Theory]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-104")]
    [InlineData(BatchState.Completed)]
    [InlineData(BatchState.Succeeded)]
    public Task AFinishedBatch_IsRemovedWithItsMembersAndAllTheyHold_OnceEachIsPastItsStatesRetention_CancellingWhatAwaits(BatchState state) =>
        AFinishedBatch_IsRemovedWithItsMembersAndAllTheyHold_OnceEachIsPastItsStatesRetention_CancellingWhatAwaitsAsync(new MemoryContinuationStore(), state);

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-145")]
    public Task ASucceededBatchWhoseMembersRetentionRemovedOneByOne_IsRemovedWithNoMemberLeft() =>
        ASucceededBatchWhoseMembersRetentionRemovedOneByOne_IsRemovedWithNoMemberLeftAsync(new MemoryContinuationStore());

    [Theory]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-104")]
    [MemberData(nameof(FinishedStates))]
    public Task AMemberNotYetPastItsStatesRetention_HoldsTheWholeBatchBack_UntilItIs(JobState lastState) =>
        AMemberNotYetPastItsStatesRetention_HoldsTheWholeBatchBack_UntilItIsAsync(new MemoryContinuationStore(), lastState);

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-188")]
    public Task ARequeuedMember_HoldsItsBatchBackWhileUnfinished_AndPostponesTheRemovalToItsNewFinish() =>
        ARequeuedMember_HoldsItsBatchBackWhileUnfinished_AndPostponesTheRemovalToItsNewFinishAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-192")]
    public Task ADeletedMember_IsSkipped_AndDoesNotHoldItsBatchBack() =>
        ADeletedMember_IsSkipped_AndDoesNotHoldItsBatchBackAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-192")]
    public Task ACall_RemovesWholeBatchesLowestIdFirst_WhileItsMembersStayWithinMaxCount_ButAlwaysOne() =>
        ACall_RemovesWholeBatchesLowestIdFirst_WhileItsMembersStayWithinMaxCount_ButAlwaysOneAsync(new MemoryContinuationStore());

    [Fact]
    [Trait("Req", "REQ-192")]
    public Task RemoveExpiredBatches_RefusesArgumentsThatBreakTheContract_AndAnUnknownBatchReadsAsNull() =>
        RemoveExpiredBatches_RefusesArgumentsThatBreakTheContract_AndAnUnknownBatchReadsAsNullAsync(new MemoryContinuationStore());

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [InlineData(JobState.Scheduled)]
    [InlineData(JobState.Awaiting)]
    public async Task AMemberStillScheduledOrAwaiting_KeepsTheBatchOpen_WhenEveryOtherMemberHasSucceeded(JobState state)
    {
        // No store operation makes a member scheduled or awaiting, so it is written directly.
        var s = new MemoryContinuationStore();
        var creation = await s.Store.CreateBatchAsync(
            new NewBatch(BatchName, [Member()], [new NewBatchContinuation(ContinuationStore.Child(), ContinuationCondition.OnBatchCompleted)]),
            ContinuationStore.Client,
            Ct);
        var held = s.Memory.InsertForTest(Member(), state, scheduledAt: state == JobState.Scheduled ? JobNode.Start.AddDays(1) : null, batchId: creation.BatchId);
        var claim = await s.ClaimAsync(creation.Members[0].JobId);

        var resolved = await s.Store.MarkJobSucceededAsync(creation.Members[0].JobId, claim.LeaseToken, "runner", null, Ct);

        (resolved!.Batches.Count, resolved.Jobs.Count).Should().Be((0, 0), "member {0} is still {1}", held, state);
        var batch = await s.Store.GetBatchAsync(creation.BatchId!, Ct);
        (batch!.State, batch.MemberCount).Should().Be((BatchState.Open, 2));
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    public async Task AnOpenBatch_IsNeverRemoved_EvenWithNoMemberLeftStored()
    {
        var s = new MemoryContinuationStore();
        var creation = await s.Store.CreateBatchAsync(new NewBatch(BatchName, [Member()], []), ContinuationStore.Client, Ct);
        s.Memory.RemoveForTest(creation.Members[0].JobId).Should().BeTrue();
        s.Clock.Now += TimeSpan.FromDays(3650);
        var tick = TimeSpan.FromTicks(1);

        (await s.Store.RemoveExpiredBatchesAsync(tick, tick, tick, 100, Cleaner, Ct)).Should().BeEmpty(
            "only a completed or succeeded batch is removed, however few members it still has");
        (await s.Store.GetBatchAsync(creation.BatchId!, Ct))!.State.Should().Be(BatchState.Open);
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    public async Task ARemovedBatch_TakesItsMembersCapturedLogsWithIt_AndLeavesTheOthersLogs()
    {
        var s = new MemoryContinuationStore();
        var creation = await s.Store.CreateBatchAsync(new NewBatch(BatchName, [Member(), Member()], []), ContinuationStore.Client, Ct);
        var (bystander, bystanderRun) = await s.ProcessingAsync();
        await CapturedLog.AppendAsync(s.Store, bystander, bystanderRun.LeaseToken, "the bystander runs");
        foreach (var member in creation.Members.Select(c => c.JobId))
        {
            var claim = await s.ClaimAsync(member);
            await CapturedLog.AppendAsync(s.Store, member, claim.LeaseToken, "attempt 1 started");
            await s.Store.MarkJobSucceededAsync(member, claim.LeaseToken, "runner", null, Ct);
        }

        s.Clock.Now += Week + TimeSpan.FromMinutes(1);

        (await s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, 100, Cleaner, Ct)).Should().ContainSingle();

        foreach (var member in creation.Members.Select(c => c.JobId))
        {
            (await s.Store.GetJobLogAsync(member, Ct)).Should().BeNull("the captured log goes with member {0}", member);
        }

        (await CapturedLog.MessagesAsync(s.Store, bystander)).Should().Equal("the bystander runs");
    }
}
