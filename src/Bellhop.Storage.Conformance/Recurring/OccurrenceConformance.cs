using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using static Bellhop.Storage.Conformance.Checks.OccurrenceStoreChecks;

namespace Bellhop.Storage.Conformance.Recurring;

/// <summary>
/// Occurrences of recurring jobs, each decided in one write against the earlier occurrences of the same name: what is in the
/// way, what each overlap policy does then, how waiting occurrences start, and how every start supersedes an earlier
/// occurrence's Unroutable job.
/// </summary>
/// <remarks>
/// The checks need a store that keeps occurrences. Every test is virtual, so a store whose engine legitimately differs overrides one with its own expectation: see
/// <see cref="StoreConformance"/>.
/// </remarks>
public abstract class OccurrenceConformance : StoreConformance
{
    /// <summary>Every overlap policy.</summary>
    public static TheoryData<OverlapPolicy> Policies => new(Enum.GetValues<OverlapPolicy>());

    /// <summary>Every state an earlier occurrence's job can be in, and whether it is unfinished there.</summary>
    public static TheoryData<JobState, bool> EarlierJobStates => new()
    {
        { JobState.Enqueued, true },
        { JobState.Processing, true },
        { JobState.Failed, true },
        { JobState.Succeeded, false },
        { JobState.DeadLettered, false },
        { JobState.Cancelled, false },
        { JobState.Unroutable, false },
    };

    /// <summary>The first occurrence starts whatever the policy, with its job created in the same write.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-221")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Policies), MemberType = typeof(OccurrenceConformance))]
    public virtual Task TheFirstOccurrence_StartsUnderEveryPolicy_EnqueuingItsJobInTheSameWrite(OverlapPolicy policy) =>
        CheckAsync(s => TheFirstOccurrence_StartsUnderEveryPolicy_EnqueuingItsJobInTheSameWriteAsync(s, policy));

    /// <summary>An occurrence for a given instant keeps it, read back in UTC.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-221")]
    public virtual Task AnOccurrenceForAGivenInstant_KeepsThatInstantInUtc() =>
        CheckAsync(AnOccurrenceForAGivenInstant_KeepsThatInstantInUtcAsync);

    /// <summary>Under Skip an unfinished earlier job skips the occurrence, and a finished or Unroutable one lets it start.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-221")]
    [Trait("Req", "REQ-222")]
    [MemberData(nameof(EarlierJobStates), MemberType = typeof(OccurrenceConformance))]
    public virtual Task UnderSkip_AnEarlierJobThatIsUnfinished_SkipsTheOccurrence_AndAFinishedOneLetsItStart(JobState state, bool unfinished) =>
        CheckAsync(s => UnderSkip_AnEarlierJobThatIsUnfinished_SkipsTheOccurrence_AndAFinishedOneLetsItStartAsync(s, state, unfinished));

    /// <summary>Under Queue an unfinished earlier job makes the occurrence wait, and a finished or Unroutable one lets it start.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-223")]
    [Trait("Req", "REQ-221")]
    [MemberData(nameof(EarlierJobStates), MemberType = typeof(OccurrenceConformance))]
    public virtual Task UnderQueue_AnEarlierJobThatIsUnfinished_MakesTheOccurrenceWait_AndAFinishedOneLetsItStart(JobState state, bool unfinished) =>
        CheckAsync(s => UnderQueue_AnEarlierJobThatIsUnfinished_MakesTheOccurrenceWait_AndAFinishedOneLetsItStartAsync(s, state, unfinished));

    /// <summary>A job the store cancelled once its lease ended counts as finished, though its handler may still run.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-239")]
    public virtual Task AJobMarkedCancelledWhileItsHandlerMayStillRun_CountsAsFinished() =>
        CheckAsync(AJobMarkedCancelledWhileItsHandlerMayStillRun_CountsAsFinishedAsync);

    /// <summary>An Unroutable job that a node with its handler brings back is in the way again.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-125")]
    public virtual Task AnUnroutableJobThatAHandlerBringsBack_IsUnfinishedAgain() =>
        CheckAsync(AnUnroutableJobThatAHandlerBringsBack_IsUnfinishedAgainAsync);

    /// <summary>An earlier occurrence whose job was deleted is not in the way.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-239")]
    public virtual Task AnEarlierJobNoLongerStored_CountsAsFinished() =>
        CheckAsync(AnEarlierJobNoLongerStored_CountsAsFinishedAsync);

    /// <summary>A skipped occurrence is recorded with its reason and no job, and leaves the processing job as it was.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "INV-205")]
    public virtual Task ASkippedOccurrence_IsRecordedWithNoJob_AndLeavesTheProcessingJobTheOnlyOne() =>
        CheckAsync(ASkippedOccurrence_IsRecordedWithNoJob_AndLeavesTheProcessingJobTheOnlyOneAsync);

    /// <summary>Two recurring jobs of one job type are decided apart, and occurrence ids increase across both.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-221")]
    public virtual Task OccurrencesOfTwoRecurringJobsOfOneJobType_AreEachDecidedOnlyAgainstTheirOwn() =>
        CheckAsync(OccurrencesOfTwoRecurringJobsOfOneJobType_AreEachDecidedOnlyAgainstTheirOwnAsync);

    /// <summary>Under Skip a waiting occurrence is in the way though the job before it succeeded.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "REQ-221")]
    public virtual Task UnderSkip_AWaitingEarlierOccurrence_IsInTheWay_ThoughNoEarlierJobIsUnfinished() =>
        CheckAsync(UnderSkip_AWaitingEarlierOccurrence_IsInTheWay_ThoughNoEarlierJobIsUnfinishedAsync);

    /// <summary>Under a queue of two, two occurrences wait with no job while the earlier job processes.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-223")]
    [Trait("Req", "REQ-233")]
    public virtual Task UnderQueue2_TwoOccurrencesWaitWithNoJob_WhileTheEarlierJobProcesses() =>
        CheckAsync(UnderQueue2_TwoOccurrencesWaitWithNoJob_WhileTheEarlierJobProcessesAsync);

    /// <summary>Under a queue of two, an occurrence waits behind a waiting one though the earlier job succeeded.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-223")]
    public virtual Task UnderQueue2_AnOccurrenceWaitsBehindAWaitingOne_ThoughTheEarlierJobSucceeded() =>
        CheckAsync(UnderQueue2_AnOccurrenceWaitsBehindAWaitingOne_ThoughTheEarlierJobSucceededAsync);

    /// <summary>Under a plain queue one occurrence waits, and the next is skipped as queue full without touching the others.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-235")]
    [Trait("Req", "REQ-233")]
    [Trait("Req", "INV-205")]
    public virtual Task UnderPlainQueue_OneOccurrenceWaits_AndTheNextIsSkippedAsQueueFull_LeavingTheOthersAlone() =>
        CheckAsync(UnderPlainQueue_OneOccurrenceWaits_AndTheNextIsSkippedAsQueueFull_LeavingTheOthersAloneAsync);

    /// <summary>A full queue skips a new occurrence though the earlier job succeeded, while its successor still waits.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-235")]
    public virtual Task UnderPlainQueue_AnOccurrenceIsSkippedAsQueueFull_ThoughTheEarlierJobSucceeded_WhileItsSuccessorStillWaits() =>
        CheckAsync(UnderPlainQueue_AnOccurrenceIsSkippedAsQueueFull_ThoughTheEarlierJobSucceeded_WhileItsSuccessorStillWaitsAsync);

    /// <summary>A queue of three and a plain queue each hold their own maximum of waiting occurrences, then skip as queue full.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-223")]
    [Trait("Req", "REQ-233")]
    [Trait("Req", "REQ-235")]
    public virtual Task Queue3AndPlainQueue_EachHoldTheirOwnMaximumOfWaitingOccurrences_ThenSkipAsQueueFull() =>
        CheckAsync(Queue3AndPlainQueue_EachHoldTheirOwnMaximumOfWaitingOccurrences_ThenSkipAsQueueFullAsync);

    /// <summary>Waiting occurrences start one at a time in the order they were created, each with the job it was created with.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-224")]
    public virtual Task WaitingOccurrences_StartOneAtATime_InCreationOrder_EachWithTheJobItWasCreatedWith() =>
        CheckAsync(WaitingOccurrences_StartOneAtATime_InCreationOrder_EachWithTheJobItWasCreatedWithAsync);

    /// <summary>A waiting occurrence starts once the earlier job finishes, however it does, and not while that job waits for its retry.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "REQ-239")]
    [InlineData(JobState.Succeeded, true)]
    [InlineData(JobState.DeadLettered, true)]
    [InlineData(JobState.Cancelled, true)]
    [InlineData(JobState.Unroutable, true)]
    [InlineData(JobState.Failed, false)]
    public virtual Task AWaitingOccurrence_StartsOnceTheEarlierJobFinishesAnyWay_ButNotWhileItWaitsForItsRetry(JobState ended, bool starts) =>
        CheckAsync(s => AWaitingOccurrence_StartsOnceTheEarlierJobFinishesAnyWay_ButNotWhileItWaitsForItsRetryAsync(s, ended, starts));

    /// <summary>A waiting start takes each recurring job's earliest occurrence, and no more than it was asked for.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-224")]
    public virtual Task StartingWaitingOccurrences_StartsEachRecurringJobsEarliest_AndNoMoreThanAsked() =>
        CheckAsync(StartingWaitingOccurrences_StartsEachRecurringJobsEarliest_AndNoMoreThanAskedAsync);

    /// <summary>
    /// Occurrences of one name created from several nodes at once are decided one after another, round after round: one
    /// starts, with one job, and the rest are skipped.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-221")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "INV-205")]
    [Trait("Req", "TECH-31")]
    public virtual Task OccurrencesOfOneNameCreatedFromSeveralNodesAtOnce_StartOneJob_AndSkipTheRest() =>
        StoreCheckAsync(async s =>
            await OccurrencesOfOneNameCreatedFromSeveralNodesAtOnce_StartOneJob_AndSkipTheRestAsync(new RecurringStore(s), await NodesAsync(s, 4), RaceRoundCount));

    /// <summary>Under Allow an occurrence starts beside a processing job and leaves it alone.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-225")]
    public virtual Task UnderAllow_AnOccurrenceStartsBesideAProcessingJob_AndLeavesItAlone() =>
        CheckAsync(UnderAllow_AnOccurrenceStartsBesideAProcessingJob_AndLeavesItAloneAsync);

    /// <summary>Under CancelPrevious an occurrence starts and requests the cancellation of a processing earlier job.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-225")]
    [Trait("Req", "REQ-135")]
    public virtual Task UnderCancelPrevious_AnOccurrenceStarts_AndRequestsTheCancellationOfAProcessingEarlierJob() =>
        CheckAsync(UnderCancelPrevious_AnOccurrenceStarts_AndRequestsTheCancellationOfAProcessingEarlierJobAsync);

    /// <summary>Under CancelPrevious an enqueued or failed earlier job is cancelled in the same write, and never retried or claimed.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-225")]
    [Trait("Req", "REQ-134")]
    [InlineData(JobState.Enqueued)]
    [InlineData(JobState.Failed)]
    public virtual Task UnderCancelPrevious_AnEnqueuedOrFailedEarlierJob_IsCancelledAtOnce(JobState state) =>
        CheckAsync(s => UnderCancelPrevious_AnEnqueuedOrFailedEarlierJob_IsCancelledAtOnceAsync(s, state));

    /// <summary>Under CancelPrevious a finished earlier job gets no cancellation.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-225")]
    [Trait("Req", "REQ-221")]
    [InlineData(JobState.Succeeded)]
    [InlineData(JobState.DeadLettered)]
    [InlineData(JobState.Cancelled)]
    public virtual Task UnderCancelPrevious_AFinishedEarlierJob_GetsNoCancellation(JobState state) =>
        CheckAsync(s => UnderCancelPrevious_AFinishedEarlierJob_GetsNoCancellationAsync(s, state));

    /// <summary>Under CancelPrevious every earlier unfinished job is asked to stop, and one already asked reports no change.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-225")]
    public virtual Task UnderCancelPrevious_EveryEarlierUnfinishedJob_IsAskedToStop() =>
        CheckAsync(UnderCancelPrevious_EveryEarlierUnfinishedJob_IsAskedToStopAsync);

    /// <summary>A start under Skip supersedes the earlier Unroutable job in the same write.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "SCN-215")]
    [Trait("Req", "REQ-221")]
    public virtual Task AStartUnderSkip_SupersedesTheEarlierUnroutableJob_InTheSameWrite() =>
        CheckAsync(AStartUnderSkip_SupersedesTheEarlierUnroutableJob_InTheSameWriteAsync);

    /// <summary>A start under Allow or CancelPrevious supersedes an earlier Unroutable job, and never a processing one.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "REQ-225")]
    [InlineData(OverlapPolicy.Allow)]
    [InlineData(OverlapPolicy.CancelPrevious)]
    public virtual Task AStartUnderAllowOrCancelPrevious_SupersedesAnEarlierUnroutableJob_WhateverElseIsInTheWay(OverlapPolicy policy) =>
        CheckAsync(s => AStartUnderAllowOrCancelPrevious_SupersedesAnEarlierUnroutableJob_WhateverElseIsInTheWayAsync(s, policy));

    /// <summary>A waiting occurrence that starts supersedes the earlier Unroutable job in the same write.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "REQ-224")]
    public virtual Task AWaitingOccurrenceThatStarts_SupersedesTheEarlierUnroutableJob_InTheSameWrite() =>
        CheckAsync(AWaitingOccurrenceThatStarts_SupersedesTheEarlierUnroutableJob_InTheSameWriteAsync);

    /// <summary>An occurrence that is skipped or waits supersedes nothing, and the later start does.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "REQ-223")]
    public virtual Task AnOccurrenceThatIsSkippedOrWaits_SupersedesNothing_AndTheLaterStartDoes() =>
        CheckAsync(AnOccurrenceThatIsSkippedOrWaits_SupersedesNothing_AndTheLaterStartDoesAsync);

    /// <summary>The occurrence calls refuse bad arguments and a cancelled token, and change nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-221")]
    public virtual Task OccurrenceCalls_RejectBadArguments_AndACancelledToken_ChangingNothing() =>
        CheckAsync(OccurrenceCalls_RejectBadArguments_AndACancelledToken_ChangingNothingAsync);

    // The time is frozen before the check reads Store, as FreezeTimeAsync may give a different one.
    private Task CheckAsync(Func<RecurringStore, Task> check) =>
        StoreCheckAsync(async s =>
        {
            await s.FreezeTimeAsync(Ct);
            await check(new RecurringStore(s));
        });
}
