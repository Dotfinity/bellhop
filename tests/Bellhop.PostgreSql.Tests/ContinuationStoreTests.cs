using Bellhop.Jobs;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.ContinuationStoreChecks;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store keeps continuations and chains, and resolves a continuation in the same write as its parent's
/// outcome, each check on a database of its own. The checks are shared with the in-memory store's tests, see
/// <see cref="ContinuationStoreChecks"/>; the cases after them follow a cancellation down a long chain, and retention through
/// finished parents and continuations in batches.
/// </summary>
public sealed class ContinuationStoreTests(PostgresServer server)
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
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(UnfinishedParents))]
    public Task AContinuationOfAnUnfinishedParent_IsStoredAwaiting_WithItsParentAndCondition_AndNothingTakesIt(JobState parent, ContinuationCondition condition) =>
        RunAsync(s => AContinuationOfAnUnfinishedParent_IsStoredAwaiting_WithItsParentAndCondition_AndNothingTakesItAsync(s, parent, condition));

    [Theory]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Outcomes))]
    public Task AParentsOutcome_ResolvesItsAwaitingContinuation_InTheSameWrite_ByItsCondition(string outcome, ContinuationCondition condition) =>
        RunAsync(s => AParentsOutcome_ResolvesItsAwaitingContinuation_InTheSameWrite_ByItsConditionAsync(s, Enum.Parse<Outcome>(outcome), condition));

    [Theory]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(EachCondition))]
    public Task AFailedAttemptThatRetries_ALeaseTakenBackForAnotherAttempt_AndAStaleRunsSuccess_ResolveNothing(ContinuationCondition condition) =>
        RunAsync(s => AFailedAttemptThatRetries_ALeaseTakenBackForAnotherAttempt_AndAStaleRunsSuccess_ResolveNothingAsync(s, condition));

    [Theory]
    [Trait("Req", "REQ-175")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(FinishedParents))]
    public Task AContinuationOfAFinishedParent_IsResolvedAtOnce_AsIfTheParentHadJustFinished(JobState parent, ContinuationCondition condition) =>
        RunAsync(s => AContinuationOfAFinishedParent_IsResolvedAtOnce_AsIfTheParentHadJustFinishedAsync(s, parent, condition));

    [Theory]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-175")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "LIV-102")]
    [Trait("Req", "TECH-37")]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public Task AnOnSuccessContinuationOfADeadLetteredParent_IsResolvedByWhatTheRequeuedParentDoes(bool addedAfterTheDeadLetter, bool requeuedParentSucceeds) =>
        RunAsync(s => AnOnSuccessContinuationOfADeadLetteredParent_IsResolvedByWhatTheRequeuedParentDoesAsync(s, addedAfterTheDeadLetter, requeuedParentSucceeds));

    [Fact]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "TECH-37")]
    public Task ACancelledStep_CancelsEveryLaterStepOfAThreeStepChain_InTheSameWrite() =>
        RunAsync(ACancelledStep_CancelsEveryLaterStepOfAThreeStepChain_InTheSameWriteAsync);

    [Fact]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "TECH-37")]
    public Task ACancellation_CascadesDownATree_ListingEachContinuationAfterTheJobItContinues() =>
        RunAsync(ACancellation_CascadesDownATree_ListingEachContinuationAfterTheJobItContinuesAsync);

    [Fact]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "TECH-37")]
    public Task AnOnFailureContinuationCancelledByItsParentsSuccess_RecordsConditionNotMet_AndTakesItsOwnContinuationsWithIt() =>
        RunAsync(AnOnFailureContinuationCancelledByItsParentsSuccess_RecordsConditionNotMet_AndTakesItsOwnContinuationsWithItAsync);

    [Fact]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "TECH-37")]
    public Task AnOperatorCancelOfAnAwaitingContinuation_RecordsReasonCancelled_CascadesBelowIt_AndTheParentsSuccessLeavesIt() =>
        RunAsync(AnOperatorCancelOfAnAwaitingContinuation_RecordsReasonCancelled_CascadesBelowIt_AndTheParentsSuccessLeavesItAsync);

    [Fact]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "TECH-37")]
    public Task AChain_StoresTheFirstStepEnqueued_AndEachLaterStepAnAwaitingOnSuccessContinuationOfTheOneBefore() =>
        RunAsync(AChain_StoresTheFirstStepEnqueued_AndEachLaterStepAnAwaitingOnSuccessContinuationOfTheOneBeforeAsync);

    [Fact]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "TECH-37")]
    public Task AChain_RunsStepByStep_AndADeadLetteredStepThatIsRequeuedAndSucceeds_CarriesItOn() =>
        RunAsync(AChain_RunsStepByStep_AndADeadLetteredStepThatIsRequeuedAndSucceeds_CarriesItOnAsync);

    [Fact]
    [Trait("Req", "REQ-170")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "TECH-37")]
    public Task ContinuationAndChainArguments_ThatBreakTheContract_AreRefused_AndNothingIsStored() =>
        RunAsync(ContinuationAndChainArguments_ThatBreakTheContract_AreRefused_AndNothingIsStoredAsync);

    [Theory]
    [Trait("Req", "INV-138")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(EachMissingParent))]
    public Task AContinuationOfAParentNoStoredJobHas_IsRefused_AndNothingIsStored(string how) =>
        RunAsync(s => AContinuationOfAParentNoStoredJobHas_IsRefused_AndNothingIsStoredAsync(s, Enum.Parse<MissingParent>(how)));

    [Theory]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "TECH-37")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.Error)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    public Task AContinuationWhoseKeyAnActiveJobHolds_StoresNothing_AndReturnsTheHolder_WhateverThePolicy(DuplicatePolicy policy) =>
        RunAsync(s => AContinuationWhoseKeyAnActiveJobHolds_StoresNothing_AndReturnsTheHolder_WhateverThePolicyAsync(s, policy));

    [Fact]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-175")]
    [Trait("Req", "TECH-37")]
    public Task AnAwaitingContinuationHoldsItsKey_AndOneStoredCancelledHoldsNone() =>
        RunAsync(AnAwaitingContinuationHoldsItsKey_AndOneStoredCancelledHoldsNoneAsync);

    [Fact]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "TECH-37")]
    public Task AChainStepWhoseKeyIsHeld_UnderError_StoresNoStep_AndTheAnswerEndsAtThatStep() =>
        RunAsync(AChainStepWhoseKeyIsHeld_UnderError_StoresNoStep_AndTheAnswerEndsAtThatStepAsync);

    [Theory]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "TECH-37")]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    public Task AChainStepWhoseKeyIsHeld_UnderAnotherPolicy_IsNotStored_AndTheNextStepContinuesTheHolder(DuplicatePolicy policy) =>
        RunAsync(s => AChainStepWhoseKeyIsHeld_UnderAnotherPolicy_IsNotStored_AndTheNextStepContinuesTheHolderAsync(s, policy));

    [Theory]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "TECH-37")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ARequeuedParent_ReleasesNoContinuationASecondTime(bool deadLettered) =>
        RunAsync(s => ARequeuedParent_ReleasesNoContinuationASecondTimeAsync(s, deadLettered));

    [Fact]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "TECH-37")]
    public Task ARequeuedCancelledParent_LeavesItsCancelledContinuationsCancelled_AndACancelLeavesAReleasedOne() =>
        RunAsync(ARequeuedCancelledParent_LeavesItsCancelledContinuationsCancelled_AndACancelLeavesAReleasedOneAsync);

    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "TECH-37")]
    public Task DeletingOrRemovingAFinishedParent_CancelsItsAwaitingContinuations_AndLeavesTheOthers() =>
        RunAsync(DeletingOrRemovingAFinishedParent_CancelsItsAwaitingContinuations_AndLeavesTheOthersAsync);

    [Fact]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "TECH-37")]
    public Task ADeletedAwaitingContinuation_IsNotResolvedByItsParentsOutcome() =>
        RunAsync(ADeletedAwaitingContinuation_IsNotResolvedByItsParentsOutcomeAsync);

    [Fact]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "TECH-37")]
    public async Task ACancelledFirstStepOfALongChain_CancelsEveryStepBelowIt_InChainOrder()
    {
        const int length = 300;
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        var steps = await s.Store.CreateChainAsync([.. Enumerable.Range(0, length).Select(_ => ContinuationStore.Child())], ContinuationStore.Client, Ct);

        var cancellation = await s.Store.CancelJobAsync(steps[0].JobId, "operator", Ct);

        cancellation!.Continuations.Jobs.Select(j => j.Id).Should().Equal(
            steps.Skip(1).Select(c => c.JobId), "no step is left awaiting, and each follows the one it continues");
        (await PostgresJobs.AllAsync(s.Db, (PostgreSqlJobStore)s.Store)).Should().AllSatisfy(j => j.State.Should().Be(JobState.Cancelled));
    }

    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-175")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "TECH-37")]
    public async Task Retention_RemovesTheFinishedParentsAndContinuations_InBatches_KeepsTheEnqueuedOnes_AndCancelsTheAwaitingOnes()
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        var succeeded = await s.CreateAsync(JobState.Succeeded);
        var released = (await s.AddAsync(succeeded, ContinuationCondition.OnSuccess))!.JobId;
        var notMet = (await s.AddAsync(succeeded, ContinuationCondition.OnFailure))!.JobId;
        var deadLettered = await s.CreateAsync(JobState.DeadLettered);
        var waiting = await s.AddAwaitingAsync(deadLettered, ContinuationCondition.OnSuccess);
        var cancelled = await s.CreateAsync(JobState.Cancelled);
        var withCancelled = (await s.AddAsync(cancelled, ContinuationCondition.OnCompletion))!.JobId;
        var all = new[] { succeeded, released, notMet, deadLettered, waiting, cancelled, withCancelled };
        foreach (var id in all)
        {
            await s.AgeAsync(id, TimeSpan.FromDays(2));
        }

        var day = TimeSpan.FromDays(1);
        var removed = new List<JobId>();
        while (await s.Store.RemoveExpiredJobsAsync(day, day, day, 2, "cleaner", Ct) is { Jobs: { Count: > 0 } batch })
        {
            batch.Count.Should().BeLessThanOrEqualTo(2);
            removed.AddRange(batch.Select(j => j.Id));
        }

        removed.Should().BeEquivalentTo([succeeded, notMet, deadLettered, cancelled, withCancelled], "a finished job goes, whether it is a parent or a continuation");
        var numbers = string.Join(", ", removed.Select(PostgresJobs.Number));
        (await s.Db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.job_transitions WHERE job_id IN ({numbers})")).Should().Be(0, "their history goes with them");
        var left = await PostgresJobs.AllAsync(s.Db, (PostgreSqlJobStore)s.Store);
        left.Select(j => (j.Id, j.State, j.ParentId)).Should().BeEquivalentTo(
            [(released, JobState.Enqueued, (JobId?)succeeded), (waiting, JobState.Cancelled, (JobId?)deadLettered)],
            "an active continuation is kept, with the id of the parent that is gone, and one awaiting that parent is cancelled with it");
        (await s.HistoryAsync(waiting))[^1].Reason.Should().Be(JobTransitionReason.ParentRemoved);
    }

    private async Task RunAsync(Func<ContinuationStore, Task> check)
    {
        await using var s = await PostgresContinuationStore.CreateAsync(server);
        await check(s);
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
