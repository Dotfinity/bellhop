using Bellhop.Jobs;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.BatchStoreChecks;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store keeps batches as the in-memory store does, each check on a database of its own: the checks are
/// shared, see <see cref="BatchStoreChecks"/>. The cases after them write a member's state or remove it by SQL, where no
/// store operation leads, and store a batch larger than any check does.
/// </summary>
public sealed class BatchStoreTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // By name: the checks' enum is internal, so a public test method cannot take it.
    public static TheoryData<string> LastMemberEnds => new(LastEnds.Select(end => end.ToString()));

    public static TheoryData<string> EveryMemberEnd => new(Enum.GetNames<MemberEnd>());

    public static TheoryData<JobState> UnfinishedStates => new(UnfinishedMemberStates);

    public static TheoryData<JobState> FinishedStates => new(JobState.Succeeded, JobState.Cancelled, JobState.DeadLettered);

    [Fact]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "TECH-37")]
    public Task ABatch_IsStoredOpen_ItsMembersEnqueuedWithItsId_AndItsContinuationsAwaitingWithItsIdAndNoParent() =>
        RunAsync(ABatch_IsStoredOpen_ItsMembersEnqueuedWithItsId_AndItsContinuationsAwaitingWithItsIdAndNoParentAsync);

    [Fact]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "TECH-37")]
    public Task BatchArguments_ThatBreakTheContract_AreRefused_AndNothingIsStored() =>
        RunAsync(BatchArguments_ThatBreakTheContract_AreRefused_AndNothingIsStoredAsync);

    [Theory]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "TECH-37")]
    [InlineData("an active job")]
    [InlineData("an earlier member")]
    [InlineData("an active job, from a continuation")]
    public Task AnEntryWhoseKeyIsHeld_UnderError_StoresNothingOfTheBatch_AndTheAnswerEndsAtThatEntry(string heldBy) =>
        RunAsync(s => AnEntryWhoseKeyIsHeld_UnderError_StoresNothingOfTheBatch_AndTheAnswerEndsAtThatEntryAsync(s, heldBy));

    [Theory]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "TECH-37")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    public Task AMemberWhoseKeyIsHeld_UnderAnotherPolicy_IsNotCreated_AndIsNoMember_SoTheBatchWaitsOnlyForTheOthers(DuplicatePolicy policy) =>
        RunAsync(s => AMemberWhoseKeyIsHeld_UnderAnotherPolicy_IsNotCreated_AndIsNoMember_SoTheBatchWaitsOnlyForTheOthersAsync(s, policy));

    [Fact]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "TECH-37")]
    public Task ABatchNoneOfWhoseMembersIsCreated_IsStoredSucceeded_AndItsContinuationsEnqueuedAtOnce() =>
        RunAsync(ABatchNoneOfWhoseMembersIsCreated_IsStoredSucceeded_AndItsContinuationsEnqueuedAtOnceAsync);

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(LastMemberEnds))]
    public Task TheLastMemberToFinish_MovesTheBatch_AndReleasesItsContinuations_InTheSameWrite(string end) =>
        RunAsync(s => TheLastMemberToFinish_MovesTheBatch_AndReleasesItsContinuations_InTheSameWriteAsync(s, Enum.Parse<MemberEnd>(end)));

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(EveryMemberEnd))]
    public Task AMemberThatEndsWithoutSucceeding_LeavesTheBatchOpen_UntilTheOthersSucceed_ThenCompleted(string end) =>
        RunAsync(s => AMemberThatEndsWithoutSucceeding_LeavesTheBatchOpen_UntilTheOthersSucceed_ThenCompletedAsync(s, Enum.Parse<MemberEnd>(end)));

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(UnfinishedStates))]
    public Task AnUnfinishedMember_KeepsTheBatchOpen_AndItsContinuationsAwaiting_WhateverTheOthersDid(JobState unfinished) =>
        RunAsync(s => AnUnfinishedMember_KeepsTheBatchOpen_AndItsContinuationsAwaiting_WhateverTheOthersDidAsync(s, unfinished));

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "TECH-37")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ACompletedBatch_IsUpgradedToSucceeded_OnceItsRequeuedMemberSucceeds_ReleasingOnlyWhatStillAwaits(bool cancelled) =>
        RunAsync(s => ACompletedBatch_IsUpgradedToSucceeded_OnceItsRequeuedMemberSucceeds_ReleasingOnlyWhatStillAwaitsAsync(s, cancelled));

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "TECH-37")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ACompletedBatch_WithADeletedMember_IsNeverUpgraded_AndOneWhoseRequeuedMemberEndsAgainWithoutSuccess_StaysCompleted(bool deleted) =>
        RunAsync(s => ACompletedBatch_WithADeletedMember_IsNeverUpgraded_AndOneWhoseRequeuedMemberEndsAgainWithoutSuccess_StaysCompletedAsync(s, deleted));

    [Fact]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "TECH-37")]
    public Task ASucceededBatch_IsFinal_SoRequeuesFailuresAndDeletesOfItsMembersMoveAndReleaseNothing() =>
        RunAsync(ASucceededBatch_IsFinal_SoRequeuesFailuresAndDeletesOfItsMembersMoveAndReleaseNothingAsync);

    [Theory]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "TECH-37")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ABatchContinuationAnOperatorCancelled_StaysCancelled_WhenItsBatchSucceedsOrCompletes(bool batchSucceeds) =>
        RunAsync(s => ABatchContinuationAnOperatorCancelled_StaysCancelled_WhenItsBatchSucceedsOrCompletesAsync(s, batchSucceeds));

    [Theory]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "TECH-37")]
    [InlineData(JobState.Enqueued)]
    [InlineData(JobState.DeadLettered)]
    public Task DeletingAParent_CancelsItsAwaitingContinuationsAndEveryOneBelow_AndLeavesTheOnesThatNoLongerAwait(JobState parentState) =>
        RunAsync(s => DeletingAParent_CancelsItsAwaitingContinuationsAndEveryOneBelow_AndLeavesTheOnesThatNoLongerAwaitAsync(s, parentState));

    [Fact]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "TECH-37")]
    public Task DeletingAnAwaitingContinuation_CancelsItsOwnContinuations_AndItsParentsOutcomeThenResolvesNothing() =>
        RunAsync(DeletingAnAwaitingContinuation_CancelsItsOwnContinuations_AndItsParentsOutcomeThenResolvesNothingAsync);

    [Fact]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "TECH-37")]
    public Task RemovingADeadLetteredParentByRetention_CancelsItsAwaitingContinuationsAndThoseBelow_InTheSameStep() =>
        RunAsync(RemovingADeadLetteredParentByRetention_CancelsItsAwaitingContinuationsAndThoseBelow_InTheSameStepAsync);

    [Fact]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "TECH-37")]
    public Task DeletingAMember_CancelsItsOwnContinuations_AndMovesItsBatch_InTheSameStep() =>
        RunAsync(DeletingAMember_CancelsItsOwnContinuations_AndMovesItsBatch_InTheSameStepAsync);

    [Theory]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "TECH-37")]
    [InlineData(BatchState.Open)]
    [InlineData(BatchState.Completed)]
    [InlineData(BatchState.Succeeded)]
    public Task RetentionOfJobs_KeepsTheMembersOfAnOpenOrCompletedBatch_AndRemovesThoseOfASucceededOneOneByOne(BatchState state) =>
        RunAsync(s => RetentionOfJobs_KeepsTheMembersOfAnOpenOrCompletedBatch_AndRemovesThoseOfASucceededOneOneByOneAsync(s, state));

    [Theory]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-104")]
    [Trait("Req", "TECH-37")]
    [InlineData(BatchState.Completed)]
    [InlineData(BatchState.Succeeded)]
    public Task AFinishedBatch_IsRemovedWithItsMembersAndAllTheyHold_OnceEachIsPastItsStatesRetention_CancellingWhatAwaits(BatchState state) =>
        RunAsync(s => AFinishedBatch_IsRemovedWithItsMembersAndAllTheyHold_OnceEachIsPastItsStatesRetention_CancellingWhatAwaitsAsync(s, state));

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "TECH-37")]
    public Task ASucceededBatchWhoseMembersRetentionRemovedOneByOne_IsRemovedWithNoMemberLeft() =>
        RunAsync(ASucceededBatchWhoseMembersRetentionRemovedOneByOne_IsRemovedWithNoMemberLeftAsync);

    [Theory]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-104")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(FinishedStates))]
    public Task AMemberNotYetPastItsStatesRetention_HoldsTheWholeBatchBack_UntilItIs(JobState lastState) =>
        RunAsync(s => AMemberNotYetPastItsStatesRetention_HoldsTheWholeBatchBack_UntilItIsAsync(s, lastState));

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "TECH-37")]
    public Task ARequeuedMember_HoldsItsBatchBackWhileUnfinished_AndPostponesTheRemovalToItsNewFinish() =>
        RunAsync(ARequeuedMember_HoldsItsBatchBackWhileUnfinished_AndPostponesTheRemovalToItsNewFinishAsync);

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "TECH-37")]
    public Task ADeletedMember_IsSkipped_AndDoesNotHoldItsBatchBack() =>
        RunAsync(ADeletedMember_IsSkipped_AndDoesNotHoldItsBatchBackAsync);

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "TECH-37")]
    public Task ACall_RemovesWholeBatchesLowestIdFirst_WhileItsMembersStayWithinMaxCount_ButAlwaysOne() =>
        RunAsync(ACall_RemovesWholeBatchesLowestIdFirst_WhileItsMembersStayWithinMaxCount_ButAlwaysOneAsync);

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "TECH-37")]
    public Task RemoveExpiredBatches_RefusesArgumentsThatBreakTheContract_AndAnUnknownBatchReadsAsNull() =>
        RunAsync(RemoveExpiredBatches_RefusesArgumentsThatBreakTheContract_AndAnUnknownBatchReadsAsNullAsync);

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "TECH-37")]
    [InlineData(JobState.Scheduled)]
    [InlineData(JobState.Awaiting)]
    public async Task AMemberStillScheduledOrAwaiting_KeepsTheBatchOpen_WhenEveryOtherMemberHasSucceeded(JobState state)
    {
        // No store operation makes a member scheduled or awaiting, so it is written directly.
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        var creation = await s.Store.CreateBatchAsync(
            new NewBatch(BatchName, [Member(), Member()], [new NewBatchContinuation(ContinuationStore.Child(), ContinuationCondition.OnBatchCompleted)]),
            ContinuationStore.Client,
            Ct);
        var (done, held) = (creation.Members[0].JobId, creation.Members[1].JobId);
        await s.Db.ExecuteAsync(FormattableString.Invariant(
            $"UPDATE bellhop.jobs SET state = {(int)state}, scheduled_at = CASE WHEN {(int)state} = 0 THEN now() + interval '1 day' END WHERE id = {PostgresJobs.Number(held)}"));
        var claim = await s.ClaimAsync(done);

        var resolved = await s.Store.MarkJobSucceededAsync(done, claim.LeaseToken, "runner", null, Ct);

        (resolved!.Batches.Count, resolved.Jobs.Count).Should().Be((0, 0), "member {0} is still {1}", held, state);
        var batch = await s.Store.GetBatchAsync(creation.BatchId!, Ct);
        (batch!.State, batch.MemberCount).Should().Be((BatchState.Open, 2));
        (await s.JobAsync(creation.Continuations[0].JobId)).State.Should().Be(JobState.Awaiting);
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "TECH-37")]
    public async Task AnOpenBatch_IsNeverRemoved_EvenWithNoMemberLeftStored()
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        var creation = await s.Store.CreateBatchAsync(new NewBatch(BatchName, [Member()], []), ContinuationStore.Client, Ct);
        await s.Db.ExecuteAsync($"DELETE FROM bellhop.jobs WHERE id = {PostgresJobs.Number(creation.Members[0].JobId)}");
        var second = TimeSpan.FromSeconds(1);

        (await s.Store.RemoveExpiredBatchesAsync(second, second, second, 100, Cleaner, Ct)).Should().BeEmpty(
            "only a completed or succeeded batch is removed, however few members it still has");
        (await s.Store.GetBatchAsync(creation.BatchId!, Ct))!.State.Should().Be(BatchState.Open);
    }

    [Fact]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "TECH-37")]
    public async Task ALargeBatch_IsStoredWhole_MovedOnlyByItsLastMember_AndRemovedInOneCallHoweverManyMembersItHas()
    {
        const int size = 2_000;
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        var creation = await s.Store.CreateBatchAsync(
            new NewBatch(BatchName, [.. Enumerable.Range(0, size).Select(_ => Member())], [new NewBatchContinuation(ContinuationStore.Child(), ContinuationCondition.OnBatchSucceeded)]),
            ContinuationStore.Client,
            Ct);
        var id = PostgresJobs.Number(new JobId(creation.BatchId!));

        creation.Members.Should().HaveCount(size).And.OnlyContain(c => c.Outcome == JobCreationOutcome.Created);
        (await s.Db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE batch_id = {id} AND continuation_condition IS NULL")).Should().Be(size);
        (await s.Store.GetBatchAsync(creation.BatchId!, Ct))!.MemberCount.Should().Be(size);

        // Every member but the last succeeds by SQL, then the last through the store: only its write moves the batch.
        var last = creation.Members[^1].JobId;
        await s.Db.ExecuteAsync(FormattableString.Invariant(
            $"UPDATE bellhop.jobs SET state = {(int)JobState.Succeeded}, enqueued_at = NULL WHERE batch_id = {id} AND continuation_condition IS NULL AND id <> {PostgresJobs.Number(last)}"));
        var claim = await s.ClaimAsync(last);
        var resolved = await s.Store.MarkJobSucceededAsync(last, claim.LeaseToken, "runner", null, Ct);

        resolved!.Batches.Should().ContainSingle().Which.State.Should().Be(BatchState.Succeeded);
        resolved.Jobs.Select(j => j.Id).Should().Equal(creation.Continuations[0].JobId);
        await s.Db.ExecuteAsync($"UPDATE bellhop.job_transitions SET at = at - interval '8 days' WHERE job_id IN (SELECT id FROM bellhop.jobs WHERE batch_id = {id})");
        await s.Db.ExecuteAsync($"UPDATE bellhop.jobs SET created_at = created_at - interval '8 days' WHERE batch_id = {id}");

        var removal = (await s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, 100, Cleaner, Ct)).Should().ContainSingle(
            "a call takes at least one whole batch, however many members it has").Which;

        removal.Members.Should().HaveCount(size);
        (await s.Db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE batch_id = {id} AND continuation_condition IS NULL")).Should().Be(0);
        (await s.Db.ScalarAsync<long>("SELECT count(*) FROM bellhop.batches")).Should().Be(0);
    }

    private async Task RunAsync(Func<ContinuationStore, Task> check)
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        await check(s);
    }
}
